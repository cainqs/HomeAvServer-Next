using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace JavLibraryCrawler.Services;

/// <summary>
/// 全库备份（程序直连 PostgreSQL 导出，不依赖 pg_dump）：
/// 在一个 REPEATABLE READ 只读事务里导出 public schema 全部表，
/// 生成可直接用 psql 恢复的 SQL（CREATE SEQUENCE / CREATE TABLE / COPY FROM stdin 数据 /
/// 索引 / 外键 / setval）并用 ZIP 压缩（backup.sql + manifest.json）。
/// 先写 .tmp 再原子改名；成功后按保留份数清理旧备份，失败不删除旧备份。
/// </summary>
public static class DbBackupService
{
    public sealed class BackupTableInfo
    {
        public string Name { get; set; } = "";
        public int RowCount { get; set; }
        public int ColumnCount { get; set; }
    }

    public sealed class BackupManifest
    {
        public string Database { get; set; } = "";
        public string GeneratedAt { get; set; } = "";
        public string PostgresVersion { get; set; } = "";
        public int TableCount { get; set; }
        public long TotalRows { get; set; }
        public List<BackupTableInfo> Tables { get; set; } = new();
    }

    /// <summary>
    /// 默认备份输出目录：优先 OneDrive/Backups/HomeAvServer（与 HomeAvServer 现网备份位置一致）；
    /// 可用环境变量 HOMEAV_BACKUP_DIR 覆盖；没有 OneDrive 时回退 ~/HomeAvServer/Backups。
    /// </summary>
    public static string DefaultOutputDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("HOMEAV_BACKUP_DIR");
            if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env.Trim());
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var oneDrive = Environment.GetEnvironmentVariable("OneDrive");
            if (string.IsNullOrWhiteSpace(oneDrive)) oneDrive = Path.Combine(home, "OneDrive");
            if (Directory.Exists(oneDrive)) return Path.Combine(oneDrive, "Backups", "HomeAvServer");
            return Path.Combine(home, "HomeAvServer", "Backups");
        }
    }

    public sealed class BackupResult
    {
        public string FilePath { get; set; } = "";
        public long FileSizeBytes { get; set; }
        public BackupManifest Manifest { get; set; } = new();
        public List<string> DeletedOldFiles { get; set; } = new();
    }

    private sealed class ColumnInfo
    {
        public string Name = "";
        public string FormattedType = "";
        public string UdtName = "";
        public bool NotNull;
        public string? DefaultExpr;
        public string Identity = "";
        public string Generated = "";
    }

    private sealed class ConstraintInfo
    {
        public string Table = "";
        public string Name = "";
        public string Type = "";
        public string Def = "";
    }

    private sealed class IndexInfo
    {
        public string Table = "";
        public string Def = "";
    }

    public static async Task<BackupResult> RunAsync(
        string connectionString,
        string databaseName,
        string outputDir,
        int keepCount,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("数据库连接串为空");
        Directory.CreateDirectory(outputDir);

        var started = DateTime.Now;
        var stamp = started.ToString("yyyyMMdd_HHmmss");
        var safeDb = Regex.Replace(string.IsNullOrWhiteSpace(databaseName) ? "database" : databaseName, @"[^A-Za-z0-9_.-]", "_");
        var finalPath = Path.Combine(outputDir, $"{safeDb}_{stamp}.zip");
        var tmpPath = finalPath + ".tmp";
        log?.Invoke($"开始备份数据库 {databaseName} → {finalPath}");

        var result = new BackupResult { FilePath = finalPath };

        try
        {
            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead);

            async Task<List<T>> QueryAsync<T>(string sql, Func<NpgsqlDataReader, T> map)
            {
                var list = new List<T>();
                await using var cmd = new NpgsqlCommand(sql, conn, tx) { CommandTimeout = 0 };
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) list.Add(map(r));
                return list;
            }

            // ── 元数据 ──
            string pgVersion = "";
            await using (var cmd = new NpgsqlCommand("SELECT version()", conn, tx))
            {
                pgVersion = (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
            }

            var tables = await QueryAsync(
                @"SELECT table_name FROM information_schema.tables
                  WHERE table_schema = 'public' AND table_type = 'BASE TABLE'
                  ORDER BY table_name",
                r => r.GetString(0));

            var columns = new Dictionary<string, List<ColumnInfo>>(StringComparer.Ordinal);
            await using (var cmd = new NpgsqlCommand(@"
                SELECT cl.relname AS table_name, a.attname, pg_catalog.format_type(a.atttypid, a.atttypmod),
                       t.typname, a.attnotnull, pg_catalog.pg_get_expr(ad.adbin, ad.adrelid) AS def,
                       a.attidentity::text, a.attgenerated::text
                FROM pg_catalog.pg_attribute a
                JOIN pg_catalog.pg_class cl ON cl.oid = a.attrelid
                JOIN pg_catalog.pg_namespace n ON n.oid = cl.relnamespace
                JOIN pg_catalog.pg_type t ON t.oid = a.atttypid
                LEFT JOIN pg_catalog.pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
                WHERE n.nspname = 'public' AND cl.relkind = 'r' AND a.attnum > 0 AND NOT a.attisdropped
                ORDER BY cl.relname, a.attnum", conn, tx))
            await using (var r = await cmd.ExecuteReaderAsync())
            {
                while (await r.ReadAsync())
                {
                    var tbl = r.GetString(0);
                    if (!columns.TryGetValue(tbl, out var list)) columns[tbl] = list = new List<ColumnInfo>();
                    list.Add(new ColumnInfo
                    {
                        Name = r.GetString(1),
                        FormattedType = r.GetString(2),
                        UdtName = r.GetString(3),
                        NotNull = r.GetBoolean(4),
                        DefaultExpr = r.IsDBNull(5) ? null : r.GetString(5),
                        Identity = r.IsDBNull(6) ? "" : r.GetString(6),
                        Generated = r.IsDBNull(7) ? "" : r.GetString(7)
                    });
                }
            }

            var sequences = await QueryAsync(
                @"SELECT sequence_name FROM information_schema.sequences
                  WHERE sequence_schema = 'public' ORDER BY sequence_name",
                r => r.GetString(0));

            var constraints = await QueryAsync(@"
                SELECT cl.relname, con.conname, con.contype::text, pg_catalog.pg_get_constraintdef(con.oid)
                FROM pg_catalog.pg_constraint con
                JOIN pg_catalog.pg_class cl ON cl.oid = con.conrelid
                JOIN pg_catalog.pg_namespace n ON n.oid = cl.relnamespace
                WHERE n.nspname = 'public' AND con.contype IN ('p','u','c','f','x')
                ORDER BY cl.relname, con.contype, con.conname",
                r => new ConstraintInfo
                {
                    Table = r.GetString(0),
                    Name = r.GetString(1),
                    Type = r.GetString(2),
                    Def = r.GetString(3)
                });

            var indexes = await QueryAsync(@"
                SELECT cl.relname, pg_catalog.pg_get_indexdef(i.indexrelid)
                FROM pg_catalog.pg_index i
                JOIN pg_catalog.pg_class cl ON cl.oid = i.indrelid
                JOIN pg_catalog.pg_class ic ON ic.oid = i.indexrelid
                JOIN pg_catalog.pg_namespace n ON n.oid = cl.relnamespace
                WHERE n.nspname = 'public' AND NOT i.indisprimary
                  AND NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_constraint con
                    WHERE con.conindid = i.indexrelid AND con.conrelid = cl.oid)
                ORDER BY cl.relname, ic.relname",
                r => new IndexInfo { Table = r.GetString(0), Def = r.GetString(1) });

            // 外键依赖 → 数据 COPY 顺序（父表在前）
            var fkEdges = await QueryAsync(@"
                SELECT cl.relname, pcl.relname
                FROM pg_catalog.pg_constraint con
                JOIN pg_catalog.pg_class cl ON cl.oid = con.conrelid
                JOIN pg_catalog.pg_class pcl ON pcl.oid = con.confrelid
                JOIN pg_catalog.pg_namespace n ON n.oid = cl.relnamespace
                WHERE n.nspname = 'public' AND con.contype = 'f'",
                r => new[] { r.GetString(0), r.GetString(1) });

            var parents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var t in tables) parents[t] = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in fkEdges)
            {
                if (parents.ContainsKey(e[0]) && parents.ContainsKey(e[1]) && e[0] != e[1])
                    parents[e[0]].Add(e[1]);
            }
            var dataOrder = TopoSort(tables, parents);

            var constraintMap = constraints.GroupBy(c => c.Table).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var indexMap = indexes.GroupBy(i => i.Table).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            // 序列默认值映射：nextval('...seq'::regclass) → (seq, table, column)
            var seqRegex = new Regex(@"nextval\('(?:public\.)?(?<seq>[^']+)'::regclass\)", RegexOptions.Compiled);
            var seqOwners = new List<(string Seq, string Table, string Column)>();
            foreach (var kv in columns)
            {
                foreach (var c in kv.Value)
                {
                    if (string.IsNullOrEmpty(c.DefaultExpr)) continue;
                    var m = seqRegex.Match(c.DefaultExpr);
                    if (m.Success) seqOwners.Add((m.Groups["seq"].Value.Trim('"'), kv.Key, c.Name));
                }
            }

            // ── 写 ZIP（backup.sql + manifest.json） ──
            var manifest = new BackupManifest
            {
                Database = databaseName,
                GeneratedAt = started.ToString("yyyy-MM-dd HH:mm:ss"),
                PostgresVersion = pgVersion,
                TableCount = tables.Count
            };

            await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var entry = zip.CreateEntry("backup.sql", CompressionLevel.Optimal);
                    await using (var es = entry.Open())
                    await using (var writer = new StreamWriter(es, new UTF8Encoding(false), 1 << 20))
                    {
                        writer.NewLine = "\n";
                        await writer.WriteLineAsync($"-- HomeAvServer PostgreSQL backup");
                        await writer.WriteLineAsync($"-- Database: {manifest.Database}");
                        await writer.WriteLineAsync($"-- Generated: {manifest.GeneratedAt}");
                        await writer.WriteLineAsync($"-- Server: {pgVersion.Replace("\r", " ").Replace("\n", " ")}");
                        await writer.WriteLineAsync("SET client_encoding = 'UTF8';");
                        await writer.WriteLineAsync("SET standard_conforming_strings = on;");
                        await writer.WriteLineAsync("SET search_path TO public;");
                        await writer.WriteLineAsync();

                        // 1) 序列（先建，供列默认值 nextval 引用）
                        foreach (var seq in sequences)
                        {
                            await writer.WriteLineAsync($"CREATE SEQUENCE public.{QuoteIdent(seq)};");
                        }
                        if (sequences.Count > 0) await writer.WriteLineAsync();

                        // 2) 建表（列 + 非外键约束内联；外键数据后再加）
                        foreach (var t in tables)
                        {
                            var cols = columns.TryGetValue(t, out var cl) ? cl : new List<ColumnInfo>();
                            var parts = new List<string>();
                            foreach (var c in cols)
                            {
                                var sb = new StringBuilder();
                                sb.Append(QuoteIdent(c.Name)).Append(' ').Append(c.FormattedType);
                                if (!string.IsNullOrEmpty(c.Identity))
                                {
                                    sb.Append(c.Identity == "a" ? " GENERATED ALWAYS AS IDENTITY" : " GENERATED BY DEFAULT AS IDENTITY");
                                }
                                else if (!string.IsNullOrEmpty(c.DefaultExpr))
                                {
                                    sb.Append(" DEFAULT ").Append(c.DefaultExpr);
                                }
                                if (c.NotNull) sb.Append(" NOT NULL");
                                parts.Add(sb.ToString());
                            }
                            if (constraintMap.TryGetValue(t, out var cons))
                            {
                                foreach (var con in cons.Where(c => c.Type != "f"))
                                    parts.Add($"CONSTRAINT {QuoteIdent(con.Name)} {con.Def}");
                            }
                            await writer.WriteLineAsync($"CREATE TABLE public.{QuoteIdent(t)} (");
                            for (int i = 0; i < parts.Count; i++)
                                await writer.WriteLineAsync("    " + parts[i] + (i < parts.Count - 1 ? "," : ""));
                            await writer.WriteLineAsync(");");
                            await writer.WriteLineAsync();
                        }

                        // 3) COPY 数据（按父表在前的顺序；单事务快照一致）
                        foreach (var t in dataOrder)
                        {
                            var cols = (columns.TryGetValue(t, out var cl) ? cl : new List<ColumnInfo>())
                                .Where(c => string.IsNullOrEmpty(c.Generated))
                                .ToList();
                            if (cols.Count == 0)
                            {
                                manifest.Tables.Add(new BackupTableInfo { Name = t, RowCount = 0, ColumnCount = 0 });
                                continue;
                            }

                            var colList = string.Join(", ", cols.Select(c => QuoteIdent(c.Name)));
                            await writer.WriteLineAsync($"COPY public.{QuoteIdent(t)} ({colList}) FROM stdin;");

                            long rowCount = 0;
                            var selectCols = string.Join(", ", cols.Select(c => QuoteIdent(c.Name)));
                            await using (var cmd = new NpgsqlCommand($"SELECT {selectCols} FROM public.{QuoteIdent(t)}", conn, tx) { CommandTimeout = 0 })
                            await using (var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
                            {
                                while (await reader.ReadAsync())
                                {
                                    for (int i = 0; i < cols.Count; i++)
                                    {
                                        if (i > 0) writer.Write('\t');
                                        if (reader.IsDBNull(i))
                                        {
                                            writer.Write("\\N");
                                        }
                                        else
                                        {
                                            var s = FormatCopyValue(reader.GetValue(i), cols[i].UdtName);
                                            writer.Write(CopyEscape(s));
                                        }
                                    }
                                    writer.Write('\n');
                                    rowCount++;
                                }
                            }
                            await writer.WriteLineAsync("\\.");
                            await writer.WriteLineAsync();

                            manifest.Tables.Add(new BackupTableInfo { Name = t, RowCount = (int)Math.Min(int.MaxValue, rowCount), ColumnCount = cols.Count });
                            manifest.TotalRows += rowCount;
                            log?.Invoke($"  导出表 {t}: {rowCount} 行");
                        }

                        // 4) 索引（数据后建，恢复更快）
                        foreach (var t in tables)
                        {
                            if (!indexMap.TryGetValue(t, out var idxs)) continue;
                            foreach (var idx in idxs)
                                await writer.WriteLineAsync(idx.Def + ";");
                        }
                        if (indexes.Count > 0) await writer.WriteLineAsync();

                        // 5) 外键约束（数据后加）
                        foreach (var t in tables)
                        {
                            if (!constraintMap.TryGetValue(t, out var cons)) continue;
                            foreach (var con in cons.Where(c => c.Type == "f"))
                                await writer.WriteLineAsync($"ALTER TABLE public.{QuoteIdent(t)} ADD CONSTRAINT {QuoteIdent(con.Name)} {con.Def};");
                        }
                        if (constraints.Any(c => c.Type == "f")) await writer.WriteLineAsync();

                        // 6) 序列值，使后续 INSERT 不撞号
                        foreach (var (seq, table, column) in seqOwners)
                        {
                            await writer.WriteLineAsync(
                                $"SELECT pg_catalog.setval('public.{QuoteIdent(seq)}', GREATEST(COALESCE((SELECT MAX({QuoteIdent(column)}) FROM public.{QuoteIdent(table)}), 0), 1), COALESCE((SELECT MAX({QuoteIdent(column)}) FROM public.{QuoteIdent(table)}), 0) > 0);");
                        }
                        await writer.WriteLineAsync();
                        await writer.WriteLineAsync("-- Backup complete");
                        await writer.FlushAsync();
                    }

                    var mEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                    await using var mStream = mEntry.Open();
                    await JsonSerializer.SerializeAsync(mStream, manifest, new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                    });
                }
                await fs.FlushAsync();
            }

            File.Move(tmpPath, finalPath, overwrite: true);
            result.Manifest = manifest;
            result.FileSizeBytes = new FileInfo(finalPath).Length;
            log?.Invoke($"备份文件已生成：{finalPath}（{result.FileSizeBytes / 1024.0 / 1024.0:0.0} MB，{manifest.TableCount} 张表，{manifest.TotalRows} 行，耗时 {(DateTime.Now - started).TotalSeconds:0.0}s）");

            // ── 保留策略：只清理本程序生成的 {db}_yyyyMMdd_HHmmss.zip，保留最新 keepCount 份 ──
            if (keepCount > 0)
            {
                var pattern = $"{safeDb}_*.zip";
                var existing = Directory.GetFiles(outputDir, pattern)
                    .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                    .ToList();
                foreach (var old in existing.Skip(keepCount))
                {
                    try
                    {
                        File.Delete(old);
                        result.DeletedOldFiles.Add(old);
                        log?.Invoke($"删除旧备份：{Path.GetFileName(old)}");
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"删除旧备份失败 {Path.GetFileName(old)}: {ex.Message}");
                    }
                }
            }

            return result;
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    private static List<string> TopoSort(List<string> tables, Dictionary<string, HashSet<string>> parents)
    {
        var remaining = new HashSet<string>(tables, StringComparer.Ordinal);
        var ordered = new List<string>(tables.Count);
        while (remaining.Count > 0)
        {
            var ready = remaining
                .Where(t => !parents.TryGetValue(t, out var ps) || ps.All(p => !remaining.Contains(p)))
                .OrderBy(t => t, StringComparer.Ordinal)
                .FirstOrDefault();
            if (ready == null)
            {
                // 循环依赖（理论上不会有）：剩余按名称顺序
                ordered.AddRange(remaining.OrderBy(t => t, StringComparer.Ordinal));
                break;
            }
            ordered.Add(ready);
            remaining.Remove(ready);
        }
        return ordered;
    }

    private static string QuoteIdent(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private static string FormatCopyValue(object value, string udtName)
    {
        switch (value)
        {
            case string s: return s;
            case bool b: return b ? "t" : "f";
            case DateOnly d: return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            case DateTime dt:
                if (string.Equals(udtName, "date", StringComparison.OrdinalIgnoreCase))
                    return dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
            case DateTimeOffset dto:
                return dto.ToString("yyyy-MM-dd HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture);
            case JsonDocument jd: return jd.RootElement.GetRawText();
            case JsonElement je: return je.GetRawText();
            case byte[] bytes: return "\\x" + Convert.ToHexString(bytes).ToLowerInvariant();
            case IFormattable f: return f.ToString(null, CultureInfo.InvariantCulture);
            default: return value.ToString() ?? "";
        }
    }

    /// <summary>COPY text 格式转义：反斜杠 / 制表符 / 换行 / 回车 / 纵向控制符。</summary>
    private static string CopyEscape(string s)
    {
        if (s.Length == 0) return s;
        bool needs = false;
        foreach (var ch in s)
        {
            if (ch == '\\' || ch == '\n' || ch == '\r' || ch == '\t' || ch == '\b' || ch == '\f' || ch == '\v')
            {
                needs = true;
                break;
            }
        }
        if (!needs) return s;

        var sb = new StringBuilder(s.Length + 16);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\v': sb.Append("\\v"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }
}
