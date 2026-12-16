using System.Net.Http;
using System.Text.Json;

namespace JavLibraryCrawler.Services;

public class EverythingService
{
    private static string EverythingBaseUrl => CrawlerSetting.EverythingBaseUrl;

    /// <summary>是否使用内置文件系统搜索（服务器本机扫描驱动器约定文件夹，跨平台，不依赖 Everything）。</summary>
    public static bool UseBuiltin
    {
        get
        {
            var mode = (CrawlerSetting.EverythingMode ?? "").Trim().ToLowerInvariant();
            if (mode == "builtin") return true;
            if (mode == "everything") return false;
            return string.IsNullOrWhiteSpace(EverythingBaseUrl);
        }
    }

    private static readonly object LocalCacheLock = new();
    private static List<LocalFileEntry> _localCache = new();
    private static DateTime _localCacheAt = DateTime.MinValue;
    private static string _localCacheRootsKey = "";
    private const int LocalCacheTtlSeconds = 600;

    private sealed class LocalFileEntry
    {
        public string Name { get; init; } = "";
        public string Dir { get; init; } = "";
        public string FullPath { get; init; } = "";
        public long Size { get; init; }
    }

    private static List<LocalFileEntry> GetLocalEntries(bool forceRefresh = false)
    {
        var roots = CrawlerSetting.LocalScanFolders
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var key = string.Join("|", roots);
        lock (LocalCacheLock)
        {
            if (!forceRefresh && _localCacheRootsKey == key && (DateTime.UtcNow - _localCacheAt).TotalSeconds < LocalCacheTtlSeconds)
                return _localCache;
            var bag = new System.Collections.Concurrent.ConcurrentBag<LocalFileEntry>();
            // 并行遍历各驱动器约定目录（SMB/网络盘逐目录延迟高，串行可能 60s+）
            Parallel.ForEach(roots, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(1, roots.Count)) }, root =>
            {
                if (!Directory.Exists(root)) return;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    {
                        var ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
                        if (!VideoExtensionList.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;
                        // 搜索缓存不逐文件 stat（SMB/网络盘上逐文件 FileInfo.Length 很慢）；命中后按需取大小
                        bag.Add(new LocalFileEntry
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
                    // 单个目录不可读/离线：跳过该目录，继续其它驱动器
                }
            });
            var list = bag.ToList();
            _localCache = list;
            _localCacheAt = DateTime.UtcNow;
            _localCacheRootsKey = key;
            return list;
        }
    }

    /// <summary>内置搜索：扫描各驱动器的约定文件夹并按文件名包含关键字过滤（不区分大小写）。</summary>
    /// <summary>预热内置搜索缓存（后台调用，避免首个搜索请求等待整盘枚举）。</summary>
    public static void WarmBuiltinCache() => _ = Task.Run(() =>
    {
        try { GetLocalEntries(forceRefresh: false); } catch { }
    });

    private List<EverythingHit> SearchBuiltin(string query, int maxResults)
    {
        var q = query.Trim();
        var results = new List<EverythingHit>();
        if (q.Length == 0) return results;
        var entries = GetLocalEntries();
        foreach (var e in entries)
        {
            if (e.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
            long size = e.Size;
            if (size < 0)
            {
                try { size = new FileInfo(e.FullPath).Length; } catch { size = 0; }
            }
            results.Add(new EverythingHit
            {
                Name = e.Name,
                Path = e.Dir,
                Size = size,
                IsFolder = false
            });
            if (results.Count >= maxResults) break;
        }
        return results;
    }

    /// <summary>内置索引扫描：返回所有本地扫描目录下的视频文件（按完整路径去重）。</summary>
    public List<EverythingLocalFile> ScanBuiltinVideoFiles()
    {
        var result = new List<EverythingLocalFile>();
        foreach (var e in GetLocalEntries(forceRefresh: true))
        {
            var dir = e.Dir;
            var folderName = Path.GetFileName(dir) ?? "";
            var driveName = Path.GetFileName(Path.GetDirectoryName(dir) ?? "") ?? "";
            result.Add(new EverythingLocalFile
            {
                DriveLetter = driveName.Length > 0 ? driveName[0] : '?',
                FolderName = folderName,
                FileName = e.Name,
                FilePath = e.FullPath,
                FileSize = e.Size
            });
        }
        return result;
    }
    private readonly HttpClient _httpClient;
    private readonly ILogger<EverythingService> _logger;

    // 目标盘符（仅这些盘）；由 CrawlerSetting.EverythingTargetDrives 配置，缺省为空。
    private static char[] TargetDrives =>
        CrawlerSetting.EverythingTargetDrives
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim()[0])
            .ToArray();

    // 每盘的目标文件夹；由 CrawlerSetting.EverythingTargetFolders 配置，缺省为空。
    private static string[] TargetFolders =>
        CrawlerSetting.EverythingTargetFolders.ToArray();

    // 视频扩展名（与 AvFileCode.VideoExtensions 保持一致）
    private static readonly string[] VideoExtensionList =
    {
        "mp4", "avi", "mkv", "mov", "wmv", "flv", "webm", "m4v",
        "mpg", "mpeg", "ts", "mts", "m2ts", "vob", "ogm", "rmvb",
        "3gp", "3g2", "f4v", "iso", "img"
    };

    public static bool IsVideoExtension(string ext)
        => !string.IsNullOrWhiteSpace(ext) && VideoExtensionList.Contains(ext.TrimStart('.').ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);

    public EverythingService(ILogger<EverythingService> logger)
    {
        _logger = logger;
        _httpClient = new HttpClient();
        _httpClient.Timeout = TimeSpan.FromMinutes(5);
    }

    /// <summary>
    /// 严格扫描某个盘的目标文件夹下所有视频文件（递归；失败抛异常，供同步服务判定整次扫描失败）。
    /// 查询语法：`"G:\keep" ext:mp4;avi;mkv;...`（Everything 的 ext: 支持分号多扩展名，且路径匹配递归子目录）。
    /// 旧写法 `G:\fin\*.mp4|*.avi|...` 中 | 是全局 OR，会匹配到盘符/目录之外的文件，已废弃。
    /// </summary>
    public async Task<List<EverythingLocalFile>> SearchVideosInFolderStrictAsync(
        char driveLetter, string folderName, int maxResults = 200000, CancellationToken ct = default)
    {
        var results = new List<EverythingLocalFile>();
        if (string.IsNullOrWhiteSpace(EverythingBaseUrl))
            throw new InvalidOperationException("Everything 未配置（Crawler:EverythingBaseUrl 为空）");

        var extFilter = string.Join(";", VideoExtensionList);
        var searchQuery = $"\"{driveLetter}:\\{folderName}\" ext:{extFilter}";
        var url = $"{EverythingBaseUrl}/?search={Uri.EscapeDataString(searchQuery)}&json=1&path_column=1&size_column=1&count={maxResults}";

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(45));

        _logger.LogInformation("Everything 查询 {Drive}:\\{Folder}", driveLetter, folderName);
        string response;
        try
        {
            using var resp = await _httpClient.GetAsync(url, linked.Token);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Everything HTTP {(int)resp.StatusCode}");
            response = await resp.Content.ReadAsStringAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Everything 查询超时：{driveLetter}:\\{folderName}");
        }

        if (string.IsNullOrWhiteSpace(response) || response.TrimStart().StartsWith('<'))
            throw new InvalidOperationException($"Everything 返回异常（空响应或 HTML）：{driveLetter}:\\{folderName}");

        using var doc = JsonDocument.Parse(response);
        if (!doc.RootElement.TryGetProperty("results", out var resultsArray) || resultsArray.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"Everything 响应缺少 results：{driveLetter}:\\{folderName}");

        var totalResults = 0;
        if (doc.RootElement.TryGetProperty("totalResults", out var tr))
        {
            if (tr.ValueKind == JsonValueKind.Number) tr.TryGetInt32(out totalResults);
            else if (tr.ValueKind == JsonValueKind.String) int.TryParse(tr.GetString(), out totalResults);
        }

        var enumerated = 0;
        foreach (var item in resultsArray.EnumerateArray())
        {
            enumerated++;
            // 跳过目录条目（Everything 中名字像视频的文件夹也会出现在结果里）
            var type = item.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : "";
            if (string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase)) continue;

            var name = item.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(name)) continue;

            var path = item.TryGetProperty("path", out var pathProp) ? pathProp.GetString() ?? "" : "";
            long size = 0;
            if (item.TryGetProperty("size", out var sizeProp))
            {
                if (sizeProp.ValueKind == JsonValueKind.Number) size = sizeProp.GetInt64();
                else if (sizeProp.ValueKind == JsonValueKind.String) long.TryParse(sizeProp.GetString(), out size);
            }

            var actualDrive = driveLetter;
            if (!string.IsNullOrEmpty(path) && path.Length >= 2 && path[1] == ':')
            {
                actualDrive = path[0];
            }
            if (TargetDrives.Length > 0 && !TargetDrives.Contains(actualDrive)) continue;

            if (string.IsNullOrEmpty(path))
                path = $"{driveLetter}:\\{folderName}";
            var fullPath = path.TrimEnd('\\', '/') + "\\" + name;

            results.Add(new EverythingLocalFile
            {
                DriveLetter = actualDrive,
                FolderName = folderName,
                FileName = name,
                FilePath = fullPath,
                FileSize = size
            });
        }

        // 结果被 count 截断 = 扫描不完整，若继续应用会把未返回的文件当成「已删除」→ 直接判失败
        if (totalResults > enumerated)
            throw new InvalidOperationException(
                $"Everything 结果被截断（totalResults={totalResults}，返回 {enumerated}）：{driveLetter}:\\{folderName}");

        return results;
    }

    /// <summary>
    /// Get sync config for drives
    /// </summary>
    public static (char[] Drives, string[] Folders) GetSyncConfig()
    {
        return (TargetDrives, TargetFolders);
    }

    /// <summary>
    /// Check if Everything service is running（3 秒短超时，Windows 关机时不挂起）
    /// </summary>
    public async Task<bool> IsServiceAvailable()
    {
        if (UseBuiltin) return true;
        try
        {
            if (string.IsNullOrWhiteSpace(EverythingBaseUrl)) return false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var response = await _httpClient.GetAsync(EverythingBaseUrl, cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Dashboard 健康检查：Everything 服务是否可达
    /// </summary>
    public async Task<object> GetHealthAsync()
    {
        if (UseBuiltin)
        {
            return new { reachable = true, url = "内置文件系统搜索", mode = "builtin", roots = CrawlerSetting.LocalScanFolders.Count };
        }
        try
        {
            // 健康检查单独设短超时：Windows 主机关机/不可达时 TCP 连接可能挂 75s+，会拖死整个 Dashboard。
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var response = await _httpClient.GetAsync(EverythingBaseUrl, cts.Token);
            return new { reachable = response.IsSuccessStatusCode, url = EverythingBaseUrl };
        }
        catch (Exception ex)
        {
            return new { reachable = false, url = EverythingBaseUrl, error = ex.Message };
        }
    }

    /// <summary>
    /// 按关键字搜索 Everything（番号 / 文件名），返回名称、路径、大小。
    /// </summary>
    public async Task<List<EverythingHit>> Search(string query, int maxResults = 200)
    {
        var results = new List<EverythingHit>();
        if (string.IsNullOrWhiteSpace(query))
        {
            return results;
        }
        if (UseBuiltin)
        {
            return SearchBuiltin(query, maxResults);
        }

        var encodedSearch = Uri.EscapeDataString(query);
        var url = $"{EverythingBaseUrl}/?search={encodedSearch}&json=1&path_column=1&size_column=1&count={maxResults}";

        try
        {
            var response = await _httpClient.GetStringAsync(url);
            if (string.IsNullOrWhiteSpace(response) || response.TrimStart().StartsWith('<'))
            {
                return results;
            }

            using var doc = JsonDocument.Parse(response);
            if (!doc.RootElement.TryGetProperty("results", out var resultsArray))
            {
                return results;
            }

            foreach (var item in resultsArray.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var n) ? n.GetString() : "";
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                var path = item.TryGetProperty("path", out var p) ? p.GetString() : "";
                var type = item.TryGetProperty("type", out var t) ? t.GetString() : "";
                var isFolder = type == "folder";
                long size = 0;
                if (!isFolder && item.TryGetProperty("size", out var s))
                {
                    if (s.ValueKind == JsonValueKind.Number)
                    {
                        size = s.GetInt64();
                    }
                    else if (s.ValueKind == JsonValueKind.String)
                    {
                        long.TryParse(s.GetString(), out size);
                    }
                }

                results.Add(new EverythingHit { Name = name, Path = path, Size = size, IsFolder = isFolder });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error searching Everything for {Query}", query);
        }

        return results;
    }
}

/// <summary>Everything 扫描得到的本地视频文件。</summary>
public class EverythingLocalFile
{
    public char DriveLetter { get; set; }
    public string FolderName { get; set; } = "";
    public string FileName { get; set; } = "";
    public string FilePath { get; set; } = "";
    public long FileSize { get; set; }
}

/// <summary>
/// Everything 搜索结果项
/// </summary>
public class EverythingHit
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public bool IsFolder { get; set; }
}
