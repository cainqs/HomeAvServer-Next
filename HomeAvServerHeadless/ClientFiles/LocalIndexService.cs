using Managers.Helper;
using Managers.Settings;
using JavLibraryCrawler.Services;
using System.Net.Http;
using System.Text.Json;

namespace HomeAvServerHeadless.ClientFiles;

/// <summary>
/// 客户端本机文件索引（供「番号播放」查找文件）：
///   - 内置模式：本机扫描客户端驱动器配置派生的全部约定文件夹（递归），10 分钟内存缓存；
///   - Everything 模式：调用客户端配置的 Everything HTTP 服务，结果仍只保留客户端扫描目录内的文件。
/// 扫描/查询全部在客户端本机完成，不调用服务器文件 API。
/// </summary>
public sealed class LocalIndexService
{
    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".avi", ".mkv", ".mov", ".wmv", ".flv", ".webm", ".m4v",
        ".mpg", ".mpeg", ".ts", ".mts", ".m2ts", ".vob", ".ogm", ".rmvb",
        ".3gp", ".3g2", ".f4v", ".iso", ".img"
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    private sealed class Entry
    {
        public string Name { get; init; } = "";
        public string Dir { get; init; } = "";
        public string FullPath { get; init; } = "";
        public long Size { get; init; } = -1;
    }

    private readonly object _lock = new();
    private List<Entry> _cache = new();
    private DateTime _cacheAt = DateTime.MinValue;
    private string _cacheKey = "";

    public void RemoveFile(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        lock (_lock)
        {
            _cache.RemoveAll(e => string.Equals(e.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void AddOrUpdateFile(string fullPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath)) return;
            if (!VideoExts.Contains(Path.GetExtension(fullPath))) return;
            var roots = Roots();
            if (roots.Count == 0 || !roots.Any(r => IsUnderRoot(fullPath, r))) return;
            var fi = new FileInfo(fullPath);
            lock (_lock)
            {
                if (_cacheKey.Length == 0) return; // 尚未加载缓存，不构造半成品
                _cache.RemoveAll(e => string.Equals(e.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
                _cache.Add(new Entry
                {
                    Name = fi.Name,
                    Dir = fi.DirectoryName ?? "",
                    FullPath = fullPath,
                    Size = fi.Length
                });
            }
        }
        catch { /* ignore */ }
    }

    public void Invalidate()
    {
        lock (_lock)
        {
            _cache = new List<Entry>();
            _cacheAt = DateTime.MinValue;
            _cacheKey = "";
        }
    }

    private List<string> Roots()
    {
        return DriveConfigStore.GetScanFolders()
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();
    }

    private static string NormRoot(string p)
    {
        try
        {
            return Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static bool IsUnderRoot(string fullPath, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var r = NormRoot(root);
        var f = fullPath;
        if (f.Length < r.Length || !f.StartsWith(r, comparison)) return false;
        if (f.Length == r.Length) return true;
        var next = f[r.Length];
        return next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar;
    }

    private static string CombinePath(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir)) return name;
        if (dir.Contains('\\') || (dir.Length >= 2 && dir[1] == ':'))
        {
            return dir.TrimEnd('\\') + "\\" + name;
        }
        return Path.Combine(dir, name);
    }

    private List<Entry> GetBuiltinEntries(bool forceRefresh = false)
    {
        var roots = Roots();
        var key = string.Join("|", roots);
        lock (_lock)
        {
            if (!forceRefresh && _cacheKey == key && (DateTime.UtcNow - _cacheAt).TotalSeconds < 600)
                return _cache;

            var bag = new System.Collections.Concurrent.ConcurrentBag<Entry>();
            Parallel.ForEach(roots, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(1, roots.Count)) }, root =>
            {
                if (!Directory.Exists(root)) return;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    {
                        var ext = Path.GetExtension(file);
                        if (!VideoExts.Contains(ext)) continue;
                        bag.Add(new Entry
                        {
                            Name = Path.GetFileName(file),
                            Dir = Path.GetDirectoryName(file) ?? root,
                            FullPath = file,
                            Size = -1
                        });
                    }
                }
                catch
                {
                    // 单个目录不可读/离线：跳过
                }
            });
            _cache = bag.ToList();
            _cacheAt = DateTime.UtcNow;
            _cacheKey = key;
            return _cache;
        }
    }

    private static bool NameMatchesCode(string fileName, string code)
    {
        var n = Path.GetFileNameWithoutExtension(fileName);
        if (n.StartsWith(code + "-", StringComparison.OrdinalIgnoreCase)) return true;
        if (n.StartsWith(code + ".", StringComparison.OrdinalIgnoreCase)) return true;
        if (n.Equals(code, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static long EntrySize(Entry e)
    {
        if (e.Size >= 0) return e.Size;
        try { return new FileInfo(e.FullPath).Length; }
        catch { return 0; }
    }

    private Task<List<Entry>> SearchBuiltinAsync(string code)
    {
        var entries = GetBuiltinEntries();
        var hits = new List<Entry>();
        foreach (var e in entries)
        {
            if (e.Name.IndexOf(code, StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (!NameMatchesCode(e.Name, code)) continue;
            hits.Add(e);
        }
        var result = hits.Select(e => new Entry { Name = e.Name, Dir = e.Dir, FullPath = e.FullPath, Size = EntrySize(e) })
            .OrderByDescending(e => e.Size)
            .ToList();
        return Task.FromResult(result);
    }

    private async Task<List<Entry>> SearchEverythingAsync(string baseUrl, string code)
    {
        var url = $"{baseUrl.TrimEnd('/')}/?search={Uri.EscapeDataString(code)}&json=1&path_column=1&size_column=1&count=200";
        var results = new List<Entry>();
        try
        {
            using var resp = await Http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return results;
            var text = await resp.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('<')) return results;
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return results;
            var roots = Roots().Select(NormRoot).ToList();
            foreach (var item in arr.EnumerateArray())
            {
                var type = item.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
                if (string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase)) continue;
                var name = item.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                var dir = item.TryGetProperty("path", out var pp) ? pp.GetString() ?? "" : "";
                if (name.Length == 0) continue;
                if (!VideoExts.Contains(Path.GetExtension(name))) continue;
                if (!NameMatchesCode(name, code)) continue;
                var full = CombinePath(dir, name);
                if (roots.Count > 0 && !roots.Any(r => IsUnderRoot(full, r))) continue;
                long size = 0;
                if (item.TryGetProperty("size", out var sp))
                {
                    if (sp.ValueKind == JsonValueKind.Number) sp.TryGetInt64(out size);
                    else if (sp.ValueKind == JsonValueKind.String) long.TryParse(sp.GetString(), out size);
                }
                results.Add(new Entry { Name = name, Dir = dir, FullPath = full, Size = size });
            }
        }
        catch
        {
            // Everything 不可达：返回空，由调用方标记未找到
        }
        return results.OrderByDescending(e => e.Size).ToList();
    }

    private async Task<List<Entry>> SearchEverythingFuzzyCandidatesAsync(string baseUrl, string query)
    {
        var normalized = SpotlightFuzzyMatcher.Normalize(query);
        var variants = new List<string>();
        void add(string value)
        {
            value = (value ?? "").Trim();
            if (value.Length > 0 && !variants.Contains(value, StringComparer.OrdinalIgnoreCase)) variants.Add(value);
        }
        add(query);
        add(normalized);
        if (normalized.Length >= 3)
        {
            var split = System.Text.RegularExpressions.Regex.Match(normalized, @"^([a-z]+)(\d+)$");
            if (split.Success) add($"{split.Groups[1].Value}-{split.Groups[2].Value}");
        }

        var roots = Roots().Select(NormRoot).ToList();
        var byPath = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var variant in variants.Take(3))
        {
            var url = $"{baseUrl.TrimEnd('/')}/?search={Uri.EscapeDataString(variant)}&json=1&path_column=1&size_column=1&count=1000";
            try
            {
                using var resp = await Http.GetAsync(url);
                if (!resp.IsSuccessStatusCode) continue;
                var text = await resp.Content.ReadAsStringAsync();
                if (string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('<')) continue;
                using var doc = JsonDocument.Parse(text);
                if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in arr.EnumerateArray())
                {
                    var type = item.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
                    if (string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase)) continue;
                    var name = item.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                    var dir = item.TryGetProperty("path", out var pp) ? pp.GetString() ?? "" : "";
                    if (name.Length == 0 || !VideoExts.Contains(Path.GetExtension(name))) continue;
                    var full = CombinePath(dir, name);
                    if (roots.Count > 0 && !roots.Any(r => IsUnderRoot(full, r))) continue;
                    long size = 0;
                    if (item.TryGetProperty("size", out var sp))
                    {
                        if (sp.ValueKind == JsonValueKind.Number) sp.TryGetInt64(out size);
                        else if (sp.ValueKind == JsonValueKind.String) long.TryParse(sp.GetString(), out size);
                    }
                    byPath[full] = new Entry { Name = name, Dir = dir, FullPath = full, Size = size };
                }
            }
            catch { /* Everything 不可达时由上层返回空结果 */ }
        }
        return byPath.Values.ToList();
    }

    public async Task<List<SpotlightRankedMatch>> SearchFuzzyAsync(string query, int limit = SpotlightFuzzyMatcher.MaxResults)
    {
        var text = (query ?? "").Trim();
        if (text.Length == 0) return new List<SpotlightRankedMatch>();
        var cfg = ClientFilesConfigStore.Current;
        var useEverything = cfg.IndexMode == "everything" && !string.IsNullOrWhiteSpace(cfg.EverythingBaseUrl);
        var entries = useEverything
            ? await SearchEverythingFuzzyCandidatesAsync(cfg.EverythingBaseUrl, text)
            : GetBuiltinEntries();
        var candidates = entries.Select(e => new SpotlightCandidate
        {
            Code = AvFileCode.ExtractCode(e.Name),
            FileName = e.Name,
            FilePath = e.FullPath,
            FileSize = e.Size >= 0 ? e.Size : 0
        });
        return SpotlightFuzzyMatcher.Search(candidates, text, limit);
    }

    public async Task<(List<(string Code, string File)> Matches, List<string> NotFound)> FindAsync(List<string> rawCodes)
    {
        var codes = rawCodes
            .Select(c => (c ?? "").Trim().ToUpperInvariant())
            .Where(c => c.Length > 0)
            .Distinct()
            .ToList();
        var matches = new List<(string Code, string File)>();
        var notFound = new List<string>();

        var cfg = ClientFilesConfigStore.Current;
        var useEverything = cfg.IndexMode == "everything" && !string.IsNullOrWhiteSpace(cfg.EverythingBaseUrl);

        foreach (var code in codes)
        {
            List<Entry> hits;
            if (useEverything)
                hits = await SearchEverythingAsync(cfg.EverythingBaseUrl, code);
            else
                hits = await SearchBuiltinAsync(code);

            if (hits.Count > 0)
                matches.Add((code, hits[0].FullPath));
            else
                notFound.Add(code);
        }

        return (matches, notFound);
    }
}
