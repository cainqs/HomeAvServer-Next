using HomeAvServer.AvPlayer;
using Managers;
using Managers.Models;
using Managers.Settings;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeAvServer;

/// <summary>
/// 后端操作门面：统一收口 Tab 里对 FileManager / OpenClashManager 的调用。
/// <list type="bullet">
/// <item><c>ApiSetting.IsLocal == true</c>  → 直接委托原 FileManager / OpenClashManager（行为零变化）。</item>
/// <item><c>IsLocal == false</c>             → 通过 HttpClient 打到 <see cref="ApiSetting.RemoteUrl"/> 的 Management API，
/// 反序列化为同样的模型返回；出错时按本地方法的默认值降级，避免 UI 崩溃。</item>
/// </list>
/// 本地文件扫描 / PotPlayer 播放 / 本地文件移动 / Redis 缓存保持不变，不走本门面。
/// </summary>
public static class Backend
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private static readonly object _clientLock = new();
    private static HttpClient? _client;
    private static string? _clientUrl;

    // WinForms UI 里多个 Tab 可能并发调远程端点；GetClient 的非线程安全重建（读取外读 _client/
    // BaseAddress）会让旧实例泄漏、新实例被并发覆盖。加锁串行化：URL 变化才重建，并 dispose 旧实例。
    private static HttpClient GetClient()
    {
        var url = (ApiSetting.RemoteUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(url))
        {
            throw new InvalidOperationException("远程 API 地址未配置");
        }

        lock (_clientLock)
        {
            if (_client == null || !string.Equals(_clientUrl, url, StringComparison.OrdinalIgnoreCase))
            {
                _clientUrl = url;
                var old = _client;
                _client = new HttpClient
                {
                    BaseAddress = new Uri(url + "/"),
                    Timeout = TimeSpan.FromMinutes(10)
                };
                old?.Dispose();

                // 部署端配置了访问令牌（AvPlayer:AuthToken）时，客户端所有远程请求带上它；
                // 未配置时行为保持现状（无鉴权）。
                if (!string.IsNullOrEmpty(AvPlayerSetting.AuthToken))
                {
                    _client.DefaultRequestHeaders.TryAddWithoutValidation("X-Auth-Token", AvPlayerSetting.AuthToken);
                }
            }

            return _client;
        }
    }

    private static async Task<T?> GetAsync<T>(string path)
    {
        var resp = await GetClient().GetAsync(path);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<T>(JsonOpts);
    }

    private static async Task<T?> PostAsync<T>(string path, object body)
    {
        var resp = await GetClient().PostAsJsonAsync(path, body, JsonOpts);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<T>(JsonOpts);
    }

    /// <summary>带超时的 POST：默认 HttpClient 超时长达 10 分钟，实时爬虫端点（/api/manual-rename/search）
    /// 可能数分钟不返回。CancelAfter 让底层请求真正被取消，而不是 UI 层 Task.WhenAny 超时后连接仍在后台挂着占资源。</summary>
    private static async Task<T?> PostAsync<T>(string path, object body, int timeoutSeconds)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var resp = await GetClient().PostAsJsonAsync(path, body, JsonOpts, cts.Token);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<T>(JsonOpts);
    }

    private static async Task<T?> DeleteAsync<T>(string path, object? body = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, path);
        if (body != null)
        {
            req.Content = JsonContent.Create(body, options: JsonOpts);
        }
        var resp = await GetClient().SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<T>(JsonOpts);
    }

    /// <summary>轮询 GET /api/operation/{opId}，直到 done/error；期间用 current/total/currentInfo 回调进度。</summary>
    private static async Task<OperationStatusDto> PollOperationAsync(
        string opId,
        IProgress<(int total, int current, string info)>? progress)
    {
        int consecutiveFailures = 0;
        while (true)
        {
            await Task.Delay(600);
            try
            {
                var st = await GetAsync<OperationStatusDto>($"/api/operation/{opId}");
                if (st == null)
                {
                    if (++consecutiveFailures > 30) throw new Exception("无法获取操作状态");
                    continue;
                }

                consecutiveFailures = 0;
                progress?.Report((st.Total, st.Current, st.CurrentInfo ?? ""));
                if (st.Status == "done" || st.Status == "error")
                {
                    return st;
                }
            }
            catch
            {
                if (++consecutiveFailures > 30) throw;
            }
        }
    }

    /// <summary>
    /// 本地 / remote 双路调度（§2.3-2）：IsLocal 直接执行 local；否则执行 remote，抛异常回退 fallback。
    /// 与原 21 个「IsLocal → try/catch」方法模板语义一致；需要把异常信息返回给 UI 的用 <see cref="RunLocalOrRemote{T}(Func{Task{T}}, Func{Task{T}}, Func{Exception, T})"/> 重载。
    /// </summary>
    private static async Task<T> RunLocalOrRemote<T>(Func<Task<T>> local, Func<Task<T>> remote, T fallback)
    {
        if (ApiSetting.IsLocal) return await local();
        try
        {
            return await remote();
        }
        catch
        {
            return fallback;
        }
    }

    private static async Task<T> RunLocalOrRemote<T>(Func<Task<T>> local, Func<Task<T>> remote, Func<Exception, T> onError)
    {
        if (ApiSetting.IsLocal) return await local();
        try
        {
            return await remote();
        }
        catch (Exception ex)
        {
            return onError(ex);
        }
    }

    // ── 115 会话（查看 / 手动保存到共享 Redis）──
    // 本地模式直接读写进程内共享 Redis；remote 模式打远端 /api/d115/session 端点
    // （远端 headless 用同一把 Redis，读到的会话天然一致）。
    public static async Task<D115SessionDto> GetD115SessionAsync()
    {
        // 会话存在共享 Redis（Win 本机与 Mac headless 指向同一 Redis）。Win 面板直读本机 Redis，
        // 不依赖远端 /api/d115/session 是否已部署——应用先升级前也能看/写。
        var (c, u, ts) = await D115RedisSessionStore.ReadWithMetaAsync();
        return new D115SessionDto { Cookie = c ?? "", UserAgent = u ?? "", UpdatedAt = ts };
    }

    public static async Task<bool> SaveD115SessionAsync(string cookie, string userAgent)
        => await D115RedisSessionStore.SaveManualAsync(cookie, userAgent);

    public sealed class D115SessionDto
    {
        public string Cookie { get; set; } = "";
        public string UserAgent { get; set; } = "";
        public long? UpdatedAt { get; set; }
    }

    // ── 115 下载器（门户「115下载」同款能力，均经 Management HTTP API）──
    // 统一走 HTTP 而非进程内 D115Service：登录/引擎在 Mac（remote 打 Mac:3200；local 打本机 3200），
    // 与 Web 门户行为完全一致——离线任务经引擎机 CDP 生成签名，下载直链在打开链接的那台机器落地。
    private static readonly object D115ClientLock = new();
    private static HttpClient? _d115Client;
    private static string? _d115ClientUrl;

    private static HttpClient GetD115Client()
    {
        if (!ApiSetting.IsLocal)
        {
            var remote = (ApiSetting.RemoteUrl ?? "").Trim().TrimEnd('/');
            if (!string.IsNullOrEmpty(remote)) return GetOrCreateD115Client(remote);
        }
        // 本地模式：WinForms 自托管 Management(3200)，挂载同一套 /api/d115/* 端点
        return GetOrCreateD115Client($"http://127.0.0.1:{ManagementSetting.Port}");
    }

    private static HttpClient GetOrCreateD115Client(string url)
    {
        lock (D115ClientLock)
        {
            if (_d115Client == null || !string.Equals(_d115ClientUrl, url, StringComparison.OrdinalIgnoreCase))
            {
                _d115ClientUrl = url;
                var old = _d115Client;
                _d115Client = new HttpClient { BaseAddress = new Uri(url + "/"), Timeout = TimeSpan.FromMinutes(3) };
                old?.Dispose();
                if (!string.IsNullOrEmpty(AvPlayerSetting.AuthToken))
                {
                    _d115Client.DefaultRequestHeaders.TryAddWithoutValidation("X-Auth-Token", AvPlayerSetting.AuthToken);
                }
            }
            return _d115Client;
        }
    }

    private static async Task<string> D115GetRawAsync(string path)
    {
        var c = GetD115Client();
        return await c.GetStringAsync(path);
    }

    private static async Task<string> D115PostRawAsync(string path, object body)
    {
        var c = GetD115Client();
        using var resp = await c.PostAsJsonAsync(path, body, JsonOpts);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync();
    }

    private static T D115Parse<T>(string raw) where T : new()
    {
        try { return JsonSerializer.Deserialize<T>(raw, JsonOpts) ?? new T(); }
        catch { return new T(); }
    }

    /// <summary>实时探测会话可用性（引擎机 CDP 或共享 Redis）。</summary>
    public static async Task<D115StatusDto> GetD115StatusAsync()
        => D115Parse<D115StatusDto>(await D115GetRawAsync("/api/d115/status"));

    /// <summary>列出 115 网盘目录/文件（cid=0 根目录）。</summary>
    public static async Task<D115FilesDto> GetD115FilesAsync(string cid = "0", int limit = 100)
        => D115Parse<D115FilesDto>(await D115GetRawAsync($"/api/d115/files?cid={Uri.EscapeDataString(cid)}&limit={limit}"));

    /// <summary>全盘搜索 115 文件。</summary>
    public static async Task<D115SearchDto> SearchD115FilesAsync(string kw, int limit = 500)
    {
        if (string.IsNullOrWhiteSpace(kw)) return new D115SearchDto { Ok = false, Msg = "kw is required" };
        return D115Parse<D115SearchDto>(await D115GetRawAsync($"/api/d115/search?kw={Uri.EscapeDataString(kw.Trim())}&limit={limit}"));
    }

    /// <summary>批量推进磁力/HTTP 链接到 115 离线任务（引擎机 CDP 生成签名）。</summary>
    public static async Task<D115OfflineDto> AddD115OfflineAsync(IEnumerable<string> urls)
        => D115Parse<D115OfflineDto>(await D115PostRawAsync("/api/d115/offline", new { urls = urls?.ToList() ?? new List<string>() }));

    /// <summary>列出 115 离线（云下载）任务。</summary>
    public static async Task<D115OfflineTasksDto> GetD115OfflineTasksAsync(string cid = "0", int limit = 100)
        => D115Parse<D115OfflineTasksDto>(await D115GetRawAsync($"/api/d115/offline-tasks?cid={Uri.EscapeDataString(cid)}&limit={limit}"));

    /// <summary>取文件下载直链（浏览器/下载器直接拉取，落在打开链接的那台机器）。</summary>
    public static async Task<D115DownloadUrlDto> GetD115DownloadUrlAsync(string pickCode)
        => D115Parse<D115DownloadUrlDto>(await D115PostRawAsync("/api/d115/download-url", new { pickCode }));

    public sealed class D115StatusDto
    {
        public bool Ok { get; set; }
        public string Msg { get; set; } = "";
        public int CookieLength { get; set; }
        public int UserAgentLength { get; set; }
    }

    public sealed class D115FilesDto
    {
        public bool? Ok { get; set; }
        public string Msg { get; set; } = "";
        public List<D115FileRowDto>? Data { get; set; }
    }

    public sealed class D115FileRowDto
    {
        public string? N { get; set; }
        public int? M { get; set; }
        public long? S { get; set; }
        public string? C { get; set; }
        public string? Cid { get; set; }
        [JsonPropertyName("pick_code")] public string? PickCode { get; set; }
    }

    public sealed class D115SearchDto
    {
        public bool? Ok { get; set; }
        public string Msg { get; set; } = "";
        public int Count { get; set; }
        public List<D115SearchHitDto>? Results { get; set; }
    }

    public sealed class D115SearchHitDto
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public long Size { get; set; }
        public string SizeText { get; set; } = "";
        public string Path { get; set; } = "";
        public string PickCode { get; set; } = "";
    }

    public sealed class D115OfflineDto
    {
        public bool Ok { get; set; }
        public string Msg { get; set; } = "";
        public int Count { get; set; }
    }

    public sealed class D115OfflineTasksDto
    {
        public bool? Ok { get; set; }
        public string Msg { get; set; } = "";
        public int Count { get; set; }
        public List<D115OfflineTaskDto>? Tasks { get; set; }
        public string Raw { get; set; } = "";
    }

    public sealed class D115OfflineTaskDto
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public long Size { get; set; }
        public string SizeText { get; set; } = "";
        public long? Status { get; set; }
        public long? Ecs { get; set; }
        public int Progress { get; set; }
        public string PickCode { get; set; } = "";
        public string TimeText { get; set; } = "";
        public string Raw { get; set; } = "";
    }

    public sealed class D115DownloadUrlDto
    {
        public bool Ok { get; set; }
        public string Url { get; set; } = "";
        public string FileName { get; set; } = "";
        public long? Size { get; set; }
        public string Msg { get; set; } = "";
        public long? Errno { get; set; }
    }

    // ── Rename ──

    public static async Task<bool> RenameAvs(string folder, IProgress<(int total, int current, string info)>? progress = null)
    {
        // 文件获取/扫描/移动永远走本机：本地模式直接本地；remote 模式也是本机扫描 + 逐文件远端解析 +
        // 本机移动（BatchRenameCoreAsync 共享同一实现），只有「名字解析」经 /api/rename/resolve 打远端。
        if (ApiSetting.IsLocal) return await FileManager.RenameAvs(folder, progress);

        Func<string, Task<RenameTarget>> resolver = async filePath =>
        {
            try
            {
                var resp = await PostAsync<RenameTarget>("/api/rename/resolve", new { path = filePath });
                return resp ?? new RenameTarget { ShouldRename = false, Message = $"\t{Path.GetFileName(filePath)} 远端解析无响应" };
            }
            catch (Exception ex)
            {
                return new RenameTarget { ShouldRename = false, Message = $"\t{Path.GetFileName(filePath)} 远端解析失败: {ex.Message}" };
            }
        };

        try
        {
            return await FileManager.BatchRenameCoreAsync(folder, resolver, progress);
        }
        catch
        {
            return false;
        }
    }

    // ── RemoveFolder ──
    // 清理文件夹 = 纯本地文件操作（扫描本机文件夹 → 本机把大于/等于阈值（默认 0.5GB）的视频移到清理目录，留下小于的）。
    // remote 模式同样走本机，与「去重」一致：远端不持有客户端本机文件，不能替客户端扫盘/移动。
    // 若把本机盘符路径 POST 到远端 /api/remove-folder/execute，服务器在自己盘上扫不到该路径
    // （通常转成「找到 0 个文件」）且该端点不回传进度、RunLocalOrRemote 又吞掉异常，
    // UI 会静默表现为「点开始不执行」——必须打本地才可见进度与结果。

    public static async Task<bool> RemoveFolders(string folder, decimal size = 0.5m, IProgress<(int total, int current, string info)>? progress = null)
        => await FileManager.RemoveFolders(folder, size, progress);

    // ── Duplicate ──
    // 去重 = 纯本地文件操作（扫描本机盘 → 按番号分组 → 本机删/移），remote 模式同样走本机，
    // 符合「文件获取/移动永远本地」原则；远端不持有客户端本地文件，不能替客户端扫盘。

    public static async Task<Dictionary<string, List<MyFileInfoWin>>> GetDuplicatedFilesForMerge(string folder, IProgress<(int total, int current)>? progress = null)
        => await FileManager.GetDuplicatedFilesForMerge(folder, progress);

    public static async Task<Dictionary<string, List<MyFileInfoWin>>> GetGlobalDuplicatedFilesForMerge(List<string> folders, IProgress<(int total, int current, string message)>? progress = null)
        => await FileManager.GetGlobalDuplicatedFilesForMerge(folders, progress);

    public static async Task<string> DuplicateClear(Dictionary<string, List<MyFileInfoWin>> entity)
        => await Task.FromResult(FileManager.DuplicateClear(entity));

    public static async Task<string> RealGenerateAutoCombineFile(Dictionary<string, List<string>> files, string folder)
        => await Task.FromResult(FileManager.RealGenerateAutoCombineFile(files, folder));

    // ── ManualRename ──

    /// <summary>
    /// 补番号前缀 = 纯本地文件操作（扫描本机文件夹 → 对本机文件改名），remote 模式同样走本机，
    /// 与「清理文件夹/删除/去重」一致：远端不持有客户端本机文件，不能替客户端改名。
    /// </summary>
    public static async Task<(int fixedCount, int skippedCount, int failedCount, List<string> details)> FixMissingCodePrefixes(
        string folder,
        IProgress<(int total, int current, string message)>? progress = null)
        => await FileManager.FixMissingCodePrefixes(folder, progress);

    public static async Task<(string matchedCode, bool hasSubtitle)> GetPossibleNameWithInfo(string filePath)
        => await RunLocalOrRemote(
            () => FileManager.GetPossibleNameWithInfo(filePath),
            async () =>
            {
                var resp = await PostAsync<MatchResponse>("/api/manual-rename/match", new { path = filePath });
                return (resp?.SuggestedCode ?? "", resp?.HasSubtitle ?? false);
            },
            ("", false));

    // ── DB query / search ──

    public static async Task<List<VideoResult>> QueryVideosAsync(string? uuid = null, string? avId = null, string? url = null, string? name = null)
        => await RunLocalOrRemote(
            () => FileManager.QueryVideosAsync(uuid, avId, url, name),
            async () =>
            {
                var q = new List<string>();
                if (!string.IsNullOrEmpty(uuid)) q.Add($"uuid={Uri.EscapeDataString(uuid)}");
                if (!string.IsNullOrEmpty(avId)) q.Add($"avId={Uri.EscapeDataString(avId)}");
                if (!string.IsNullOrEmpty(url)) q.Add($"url={Uri.EscapeDataString(url)}");
                if (!string.IsNullOrEmpty(name)) q.Add($"name={Uri.EscapeDataString(name)}");

                var path = "/api/database/videos/query" + (q.Count > 0 ? "?" + string.Join("&", q) : "");
                return await GetAsync<List<VideoResult>>(path) ?? new List<VideoResult>();
            },
            new List<VideoResult>());

    public static async Task<List<VideoResult>> SearchJav(string content)
        => await RunLocalOrRemote(
            () => FileManager.SearchJav(content),
            async () =>
            {
                // 远端实时爬虫搜索（/api/manual-rename/search）可能数分钟不返回：单请求 30s 上限，
                // 真正取消底层 HttpClient——UI 层 LoadKeepVideo 的 2s WhenAny 超时后，后台连接不再黑着占 10 分钟。
                var resp = await PostAsync<SearchResponse>("/api/manual-rename/search", new { query = content }, timeoutSeconds: 30);
                return resp?.Candidates?.Select(ToVideoResult).ToList() ?? new List<VideoResult>();
            },
            new List<VideoResult>());

    public static async Task<List<VideoResult>> SearchDatabaseVideosAsync(string code)
        => await RunLocalOrRemote(
            () => FileManager.SearchDatabaseVideosAsync(code),
            async () =>
            {
                var resp = await PostAsync<DbSearchResponse>("/api/db/search", new { keyword = code });
                return resp?.Videos?.Select(ToVideoResult).ToList() ?? new List<VideoResult>();
            },
            new List<VideoResult>());

    public static async Task<string> RefreshCoverFromJavBusAsync(VideoResult video)
        => await RunLocalOrRemote(
            () => FileManager.RefreshCoverFromJavBusAsync(video),
            async () =>
            {
                var req = new
                {
                    code = video.Code,
                    title = video.Title,
                    url = video.Url,
                    coverImage = video.CoverImage,
                    uuid = video.Uuid,
                    infos = video.Infos,
                    site = video.Site,
                    releaseDate = video.ReleaseDate,
                    fileNameWithoutExtension = video.FileNameWithoutExtension
                };

                var resp = await PostAsync<RefreshCoverResponse>("/api/db/refresh-cover", req);
                return resp?.Cover;
            },
            (string)null);

    public static async Task<DatabaseMetadata> GetDatabaseMetadata()
        => await RunLocalOrRemote(
            () => FileManager.GetDatabaseMetadata(),
            async () => await GetAsync<DatabaseMetadata>("/api/database/metadata") ?? new DatabaseMetadata(),
            new DatabaseMetadata());

    public static async Task<List<VideoResult>> GetAllDatabaseVideosAsync()
        => await RunLocalOrRemote(
            () => FileManager.GetAllDatabaseVideosAsync(),
            async () => await GetAsync<List<VideoResult>>("/api/database/videos/all") ?? new List<VideoResult>(),
            new List<VideoResult>());

    // ── PlayTab（组合：远端取全量视频 + 本地文件匹配）──

    public static async Task<List<PlayTabFileItem>> GetPlayTabFileItems(
        List<MyFileInfoWin> allFiles,
        bool forceRefresh = false,
        IProgress<(int current, int total, string message)>? progress = null)
    {
        if (ApiSetting.IsLocal) return await FileManager.GetPlayTabFileItems(allFiles, forceRefresh, progress);
        var videos = await GetAllDatabaseVideosAsync();
        return FileManager.MatchPlayTabFileItems(allFiles, videos);
    }

    // ── PlayHistory ──

    public static async Task<int> GetPlayHistory(string file)
        => await RunLocalOrRemote(
            () => FileManager.GetPlayHistory(file),
            async () => await GetAsync<int>($"/api/playhistory/{Uri.EscapeDataString(file)}"),
            0);

    public static async Task<int> SetPlayHistory(string file)
        => await RunLocalOrRemote(
            () => FileManager.SetPlayHistory(file),
            async () => await PostAsync<int>("/api/playhistory", new { fileName = file }),
            0);

    public static async Task<bool> ResetPlayHistory(List<string> files)
        => await RunLocalOrRemote(
            () => FileManager.ResetPlayHistory(files),
            async () => await DeleteAsync<bool>("/api/playhistory", files),
            false);

    // ── 文件删除（§2.3-7）──
    // 删除 = 纯本地文件操作（对本机文件 File.Delete），remote 模式同样走本机，与「去重/清理文件夹」一致：
    // 远端不持有客户端本机文件，若把 Windows 盘符路径 POST 到远端 /api/playtab/delete，
    // Mac 服务器在自己盘上删不到，静默返回 false → UI 表现为「点了删除但文件还在」。

    /// <summary>
    /// 删除单个文件：始终走本机 File.Delete，成功返回 true；路径不存在或删除失败返回 false。</summary>
    public static async Task<bool> DeleteFile(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Backend.DeleteFile] 删除失败 {path}: {ex.Message}");
            return false;
        }
    }

    // ── OpenClash ──

    public static async Task<Dictionary<string, ClashProxyGroup>> GetProxiesAsync()
        => await RunLocalOrRemote(
            () => OpenClashManager.GetProxiesAsync(),
            async () => ToDict(await GetAsync<OpenClashResponse>("/api/openclash/proxies")),
            new Dictionary<string, ClashProxyGroup>());

    public static async Task<bool> SwitchProxyAsync(string groupName, string proxyName)
        => await RunLocalOrRemote(
            () => OpenClashManager.SwitchProxyAsync(groupName, proxyName),
            async () =>
            {
                var resp = await PostAsync<SwitchResponse>("/api/openclash/switch", new { group = groupName, node = proxyName });
                return resp?.Success == true;
            },
            false);

    public static async Task<int> TestDelayAsync(string proxyName, int timeout = 3000)
        => await RunLocalOrRemote(
            () => OpenClashManager.TestDelayAsync(proxyName, timeout),
            async () =>
            {
                var resp = await PostAsync<DelayResponse>("/api/openclash/delay", new { node = proxyName });
                return resp?.Delay ?? -1;
            },
            -1);

    // ── 映射助手 ──

    private static VideoResult ToVideoResult(DbSearchVideo v)
    {
        return new VideoResult
        {
            Id = v.Id,
            Code = v.Code ?? "",
            Title = v.Title ?? "",
            Actors = v.Actors ?? new List<string>(),
            Director = v.Director ?? "",
            Publisher = v.Publisher ?? "",
            CoverImage = v.Cover ?? "",
            Url = v.Url ?? "",
            Uuid = v.Uuid ?? "",
            Infos = v.Infos ?? "",
            AvLength = v.AvLength,
            LocalPic = v.LocalPic ?? "",
            Site = v.Site,
            ReleaseDate = ParseDate(v.ReleaseDate),
            FileNameWithoutExtension = v.FileNameWithoutExtension ?? ""
        };
    }

    private static VideoResult ToVideoResult(CandidateDto c)
    {
        return new VideoResult { Code = c.Code ?? "", Title = c.Title ?? "", CoverImage = c.Cover ?? "" };
    }

    private static DateTime? ParseDate(string? s)
    {
        return DateTime.TryParse(s, out var d) ? d : (DateTime?)null;
    }

    private static Dictionary<string, ClashProxyGroup> ToDict(OpenClashResponse? resp)
    {
        var ret = new Dictionary<string, ClashProxyGroup>(StringComparer.Ordinal);
        if (resp?.Groups == null) return ret;

        foreach (var g in resp.Groups)
        {
            if (string.IsNullOrEmpty(g.Name)) continue;
            ret[g.Name] = new ClashProxyGroup
            {
                Name = g.Name,
                Type = g.Type ?? "",
                Now = g.Now ?? "",
                All = g.Nodes?.Select(n => n.Name).Where(n => !string.IsNullOrEmpty(n)).ToList() ?? new List<string>(),
                History = new List<ClashDelayHistory>()
            };
        }
        return ret;
    }

    // ── 远端响应 DTO（camelCase，大小写不敏感匹配）──

    private class OpResponse
    {
        public string OpId { get; set; } = "";
        public string Status { get; set; } = "";
    }

    private class DeleteFileResponse
    {
        public bool Success { get; set; }
    }

    private class OperationStatusDto
    {
        public string Type { get; set; } = "";
        public string Status { get; set; } = "";
        public int Total { get; set; }
        public int Current { get; set; }
        public string CurrentInfo { get; set; } = "";
        public string Error { get; set; } = "";
        public FixCodeResultDto? Result { get; set; }
    }

    private class FixCodeResultDto
    {
        public int FixedCount { get; set; }
        public int SkippedCount { get; set; }
        public int FailedCount { get; set; }
        public List<string> Details { get; set; } = new();
    }

    private class MatchResponse
    {
        public string? SuggestedCode { get; set; }
        public bool HasSubtitle { get; set; }
    }

    private class SearchResponse
    {
        public List<CandidateDto>? Candidates { get; set; }
    }

    private class CandidateDto
    {
        public string? Code { get; set; }
        public string? Title { get; set; }
        public string? Cover { get; set; }
    }

    private class DbSearchResponse
    {
        public List<DbSearchVideo>? Videos { get; set; }
    }

    private class DbSearchVideo
    {
        public int Id { get; set; }
        public string? Code { get; set; }
        public string? Title { get; set; }
        public List<string>? Actors { get; set; }
        public string? Director { get; set; }
        public string? Publisher { get; set; }
        public string? Cover { get; set; }
        public string? Url { get; set; }
        public string? Uuid { get; set; }
        public string? Infos { get; set; }
        public int? AvLength { get; set; }
        public string? LocalPic { get; set; }
        public int? Site { get; set; }
        public string? ReleaseDate { get; set; }
        public string? FileNameWithoutExtension { get; set; }
    }

    private class RefreshCoverResponse
    {
        public string? Cover { get; set; }
    }

    private class OpenClashResponse
    {
        public List<OpenClashGroupDto>? Groups { get; set; }
    }

    private class OpenClashGroupDto
    {
        public string? Name { get; set; }
        public string? Type { get; set; }
        public string? Now { get; set; }
        public List<OpenClashNodeDto>? Nodes { get; set; }
    }

    private class OpenClashNodeDto
    {
        public string? Name { get; set; }
    }

    private class SwitchResponse
    {
        public bool Success { get; set; }
    }

    private class DelayResponse
    {
        public int Delay { get; set; }
    }
}
