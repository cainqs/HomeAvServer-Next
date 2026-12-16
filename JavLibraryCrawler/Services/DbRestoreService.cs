using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace JavLibraryCrawler.Services;

/// <summary>
/// 全库恢复（与 DbBackupService 的 zip 格式配套：backup.sql + manifest.json）。
/// 直接流式执行 backup.sql：普通 SQL 逐条执行；COPY ... FROM stdin 数据块用 Npgsql 文本 COPY 导入。
/// 默认只允许导入到「空库」（无表的库，或表存在但所有表行数为 0——例如引擎启动自动建表后的库）；
/// 目标库已有数据时必须传 replaceExisting=true，会先 DROP SCHEMA public CASCADE 重建。
/// </summary>
public static class DbRestoreService
{
    public sealed class RestoreResult
    {
        public string FilePath { get; set; } = "";
        public DbBackupService.BackupManifest Manifest { get; set; } = new();
        public int TableCount { get; set; }
        public long TotalRows { get; set; }
        public int CopyBlocks { get; set; }
        public long ElapsedMs { get; set; }
    }

    public static async Task<RestoreResult> RunAsync(
        string connectionString,
        string databaseName,
        string zipPath,
        bool replaceExisting = false,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("数据库连接串为空");
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            throw new FileNotFoundException("备份文件不存在", zipPath);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var zipFullPath = Path.GetFullPath(zipPath);
        log?.Invoke($"开始读取备份：{zipFullPath}");

        using var zip = ZipFile.OpenRead(zipFullPath);
        var sqlEntry = zip.GetEntry("backup.sql")
            ?? throw new InvalidDataException("备份 zip 缺少 backup.sql，无法导入");
        var manifestEntry = zip.GetEntry("manifest.json")
            ?? throw new InvalidDataException("备份 zip 缺少 manifest.json，无法导入");

        DbBackupService.BackupManifest manifest;
        await using (var ms = manifestEntry.Open())
        {
            manifest = await JsonSerializer.DeserializeAsync<DbBackupService.BackupManifest>(ms, cancellationToken: ct)
                       ?? throw new InvalidDataException("manifest.json 解析失败");
        }

        var csb = new NpgsqlConnectionStringBuilder(connectionString);
        if (!string.IsNullOrWhiteSpace(databaseName))
            csb.Database = databaseName;

        await EnsureDatabaseExistsAsync(csb, databaseName, log, ct);

        await using var conn = new NpgsqlConnection(csb.ConnectionString);
        await conn.OpenAsync(ct);

        var existingTables = await ListPublicTablesAsync(conn, ct);
        if (existingTables.Count > 0 && !replaceExisting)
        {
            var rows = 0L;
            foreach (var t in existingTables)
            {
                await using var countCmd = new NpgsqlCommand($"SELECT count(*) FROM public.{QuoteIdent(t)}", conn) { CommandTimeout = 0 };
                rows += Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct));
                if (rows > 0) break;
            }
            if (rows > 0)
                throw new InvalidOperationException(
                    $"目标数据库 public schema 已有 {existingTables.Count} 张表且包含数据；如确认覆盖请传入 replaceExisting/--replace");
        }

        log?.Invoke($"重置 public schema（原表数 {existingTables.Count}，replace={replaceExisting}）…");
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var drop = new NpgsqlCommand("DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;", conn, tx) { CommandTimeout = 0 })
        {
            await drop.ExecuteNonQueryAsync(ct);
        }

        long totalRows = 0;
        int copyBlocks = 0;

        // 逐行解析 backup.sql：普通语句累积到行尾分号；COPY ... FROM stdin; 后进入数据块直到单独一行 \.
        using var stream = sqlEntry.Open();
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 20);
        var pending = new StringBuilder();
        var lineNo = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            lineNo++;

            if (pending.Length == 0)
            {
                var t = line.Trim();
                if (t.Length == 0 || t.StartsWith("--", StringComparison.Ordinal)) continue;
            }

            pending.Append(line);
            pending.Append('\n');

            if (!line.TrimEnd().EndsWith(';')) continue;

            var stmt = pending.ToString().Trim();
            pending.Clear();

            if (stmt.StartsWith("COPY ", StringComparison.OrdinalIgnoreCase))
            {
                var copySql = stmt[..^1].TrimEnd(); // 去掉结尾分号
                long blockRows = 0;
                await using (var writer = await conn.BeginTextImportAsync(copySql, ct))
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        var dataLine = await reader.ReadLineAsync(ct);
                        if (dataLine == null)
                            throw new InvalidDataException($"备份文件在 COPY 数据块中意外结束（第 {lineNo} 行附近）");
                        lineNo++;
                        if (dataLine == "\\.") break;
                        await writer.WriteLineAsync(dataLine.AsMemory(), ct);
                        blockRows++;
                    }
                }
                copyBlocks++;
                totalRows += blockRows;
                log?.Invoke($"  COPY #{copyBlocks}: {blockRows} 行");
            }
            else
            {
                stmt = NormalizeLegacySetval(stmt);
                await using var cmd = new NpgsqlCommand(stmt, conn, tx) { CommandTimeout = 0 };
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        if (pending.ToString().Trim().Length > 0)
        {
            var tail = pending.ToString().Trim();
            if (!tail.StartsWith("--", StringComparison.Ordinal))
            {
                await using var cmd = new NpgsqlCommand(tail, conn) { CommandTimeout = 0 };
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        await tx.CommitAsync(ct);

        try
        {
            await using var analyze = new NpgsqlCommand("ANALYZE", conn) { CommandTimeout = 0 };
            await analyze.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            log?.Invoke($"ANALYZE 跳过：{ex.Message}");
        }

        var tablesAfter = await ListPublicTablesAsync(conn, ct);
        log?.Invoke($"恢复完成：tables={tablesAfter.Count}，拷贝数据块 {copyBlocks} 个，共 {totalRows} 行，耗时 {sw.Elapsed.TotalSeconds:0.0}s");

        return new RestoreResult
        {
            FilePath = zipFullPath,
            Manifest = manifest,
            TableCount = tablesAfter.Count,
            TotalRows = totalRows,
            CopyBlocks = copyBlocks,
            ElapsedMs = sw.ElapsedMilliseconds
        };
    }

    private static async Task EnsureDatabaseExistsAsync(
        NpgsqlConnectionStringBuilder csb, string databaseName, Action<string>? log, CancellationToken ct)
    {
        try
        {
            await using var test = new NpgsqlConnection(csb.ConnectionString);
            await test.OpenAsync(ct);
            return;
        }
        catch (PostgresException ex) when (ex.SqlState == "3D000")
        {
            // 数据库不存在 → 连到 postgres 维护库创建
        }
        catch (Exception)
        {
            throw;
        }

        var targetDb = string.IsNullOrWhiteSpace(databaseName) ? csb.Database ?? "javlibrary" : databaseName;
        var maint = new NpgsqlConnectionStringBuilder(csb.ConnectionString) { Database = "postgres" };
        await using var conn = new NpgsqlConnection(maint.ConnectionString);
        await conn.OpenAsync(ct);
        log?.Invoke($"目标数据库 {targetDb} 不存在，创建数据库…");
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE {QuoteIdent(targetDb)}", conn) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<string>> ListPublicTablesAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var tables = new List<string>();
        await using var cmd = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE' ORDER BY table_name", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) tables.Add(r.GetString(0));
        return tables;
    }

    /// <summary>
    /// 兼容旧版备份：旧格式 setval 对空表写成 COALESCE(MAX(...), 0), true，PostgreSQL 会报
    /// "value 0 is out of bounds for sequence"；这里改写成空表用 (1, false)、有数据用 (max, true)。
    /// </summary>
    private static string NormalizeLegacySetval(string stmt)
    {
        if (!stmt.Contains("pg_catalog.setval", StringComparison.OrdinalIgnoreCase)) return stmt;
        var m = Regex.Match(stmt,
            @"^SELECT\s+pg_catalog\.setval\('(?<seq>[^']+)',\s*COALESCE\(\(SELECT\s+MAX\((?<col>""[^""]+"")\)\s+FROM\s+public\.(?<table>""[^""]+"")\),\s*0\),\s*true\);?$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (m.Success)
        {
            var seq = m.Groups["seq"].Value;
            var col = m.Groups["col"].Value;
            var table = m.Groups["table"].Value;
            return $"SELECT pg_catalog.setval('{seq}', GREATEST(COALESCE((SELECT MAX({col}) FROM public.{table}), 0), 1), COALESCE((SELECT MAX({col}) FROM public.{table}), 0) > 0)";
        }
        var literal = Regex.Match(stmt, @"pg_catalog\.setval\('(?<seq>[^']+)',\s*0,\s*true\)", RegexOptions.IgnoreCase);
        if (literal.Success)
            return $"SELECT pg_catalog.setval('{literal.Groups["seq"].Value}', 1, false)";
        return stmt;
    }

    private static string QuoteIdent(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
}
