using Npgsql;

namespace JavLibraryCrawler.Services;

/// <summary>小模型识别出的固定文件名替换模式（存 PostgreSQL filename_patterns 表）。</summary>
public sealed class RenamePattern
{
    public long Id { get; set; }
    public string Pattern { get; set; } = "";
    public string Replacement { get; set; } = "";
    public bool IsRegex { get; set; }
    public string Description { get; set; } = "";
}

public static class RenamePatternStore
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static List<RenamePattern> _cache = null;
    private static DateTime _cacheAt = DateTime.MinValue;
    private static bool _tableReady;

    private static NpgsqlConnection Open() => new(CrawlerSetting.DbConnectionString);

    private static async Task EnsureTableAsync(NpgsqlConnection conn)
    {
        if (_tableReady) return;
        const string sql = @"
            CREATE TABLE IF NOT EXISTS filename_patterns (
                id SERIAL PRIMARY KEY,
                pattern TEXT NOT NULL UNIQUE,
                replacement TEXT NOT NULL DEFAULT '',
                is_regex BOOLEAN NOT NULL DEFAULT FALSE,
                description TEXT,
                hit_count INT NOT NULL DEFAULT 0,
                created_at TIMESTAMPTZ DEFAULT NOW()
            );";
        using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
        _tableReady = true;
    }

    public static async Task<List<RenamePattern>> GetPatternsAsync(bool force = false)
    {
        if (!force && _cache != null && DateTime.UtcNow - _cacheAt < TimeSpan.FromSeconds(60)) return _cache;
        if (string.IsNullOrWhiteSpace(CrawlerSetting.DbConnectionString)) return new List<RenamePattern>();
        await Gate.WaitAsync();
        try
        {
            if (!force && _cache != null && DateTime.UtcNow - _cacheAt < TimeSpan.FromSeconds(60)) return _cache;
            await using var conn = Open();
            await conn.OpenAsync();
            await EnsureTableAsync(conn);
            var list = new List<RenamePattern>();
            using var cmd = new NpgsqlCommand("SELECT id, pattern, replacement, is_regex, COALESCE(description,'') FROM filename_patterns ORDER BY id DESC", conn);
            using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new RenamePattern
                {
                    Id = r.GetInt64(0),
                    Pattern = r.GetString(1),
                    Replacement = r.IsDBNull(2) ? "" : r.GetString(2),
                    IsRegex = !r.IsDBNull(3) && r.GetBoolean(3),
                    Description = r.IsDBNull(4) ? "" : r.GetString(4)
                });
            }
            _cache = list;
            _cacheAt = DateTime.UtcNow;
            return list;
        }
        catch
        {
            return _cache ?? new List<RenamePattern>();
        }
        finally { Gate.Release(); }
    }

    public static async Task SavePatternAsync(string pattern, string replacement, bool isRegex, string description)
    {
        pattern = (pattern ?? "").Trim();
        if (pattern.Length == 0 || pattern.Length > 500) return;
        replacement ??= "";
        if (string.IsNullOrWhiteSpace(CrawlerSetting.DbConnectionString)) return;
        await Gate.WaitAsync();
        try
        {
            await using var conn = Open();
            await conn.OpenAsync();
            await EnsureTableAsync(conn);
            const string sql = @"INSERT INTO filename_patterns(pattern, replacement, is_regex, description)
                                 VALUES (@p, @r, @x, @d)
                                 ON CONFLICT (pattern) DO UPDATE SET replacement = EXCLUDED.replacement, is_regex = EXCLUDED.is_regex, description = EXCLUDED.description";
            using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("p", pattern);
            cmd.Parameters.AddWithValue("r", replacement);
            cmd.Parameters.AddWithValue("x", isRegex);
            cmd.Parameters.AddWithValue("d", (description ?? "").Length > 500 ? description[..500] : (description ?? ""));
            await cmd.ExecuteNonQueryAsync();
            _cache = null;
            _cacheAt = DateTime.MinValue;
        }
        catch { /* 保存失败不影响本次重命名 */ }
        finally { Gate.Release(); }
    }

    public static string ApplyPattern(string fileName, RenamePattern p)
    {
        if (p == null || string.IsNullOrWhiteSpace(p.Pattern)) return fileName;
        try
        {
            if (p.IsRegex)
                return System.Text.RegularExpressions.Regex.Replace(fileName, p.Pattern, p.Replacement ?? "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return fileName.Replace(p.Pattern, p.Replacement ?? "", StringComparison.OrdinalIgnoreCase);
        }
        catch { return fileName; }
    }

    public static async Task<string> ApplyPatternsAsync(string fileName)
    {
        var patterns = await GetPatternsAsync();
        var text = fileName;
        foreach (var p in patterns) text = ApplyPattern(text, p);
        return text;
    }
}
