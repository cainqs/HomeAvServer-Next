using System.Net;
using System.Net.WebSockets;
using System.Diagnostics;
using System.Text;
using JavLibraryCrawler.Services;
using Managers.Helper;
using Managers.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 测试功能：通过 CDP 驱动本机正在运行的 115Chrome（Chromium，--remote-debugging-port），
/// 让 115 网盘的 SPA 自己生成带签名的请求，从而：
///   - 列出网盘文件（webapi.115.com/files，需 Cookie + UA，无签名）
///   - 用磁力/HTTP 链接发起一个离线下载任务（clouddownload.115.com/web/?ac=add_task_urls，
///     签名由页面自身计算，不在此处逆向 sign，避免 115 改动时失效）
///
/// 设计约束（见 CLAUDE.md）：
///   - 真实登录态存在于引擎机（Mac）自动化 115Chrome 的 profile 里；GetSessionAsync 按需先探
///     本机 CDP 直读、再回退共享 Redis（d115:cookie / d115:useragent，TTL~2h）。Windows 端
///     2026-12-03 起停用 CDP 115（不再周期保鲜/驱动浏览器），仅读写共享 Redis 会话。
///     旧「不留存明文」约束已在 2026-11 有意松绑（用户拍板）。
///   - 纯托管逻辑，无 WinForms / System.Drawing 依赖，故放 AvPlayer/*.cs 由两个 server 形态共享。
/// </summary>
public class D115Service
{
    private readonly int _port;             // 115Chrome 的 --remote-debugging-port
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    // 目录扫描专用（大目录一页 1000 条可能较慢，给更长超时）
    private readonly HttpClient _scanHttp = new() { Timeout = TimeSpan.FromSeconds(60) };

    public D115Service(int port = 0) => _port = port > 0 ? port : D115Setting.Port;

    /// <summary>
    /// 取 115 登录会话：本地 115Chrome(CDP) 优先，不可用/失败则回退共享 Redis（供 Mac headless 使用）。
    /// 两者皆空时抛清晰错误，引导先去 Windows 端登录。
    /// </summary>
    private async Task<(string cookie, string ua)> GetSessionAsync(CancellationToken ct = default)
    {
        // 1) 本机 115Chrome（CDP）优先（Windows 或 Mac 引擎均可）；2s 探测不到直接走共享 Redis，避免 30s 空转
        if (await IsCdpAvailableAsync(_port, TimeSpan.FromSeconds(2)))
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5)); // 本地读限制 5s，不阻塞 API 太久
                var (cookie, ua) = await ReadSessionFromBrowserAsync(_port, cts.Token);
                if (!string.IsNullOrWhiteSpace(cookie)) return (cookie, ua);
                Log.Debug("[D115Service] 本地浏览器无 115 登录 Cookie，尝试共享 Redis");
            }
            catch (Exception ex)
            {
                Log.Debug($"[D115Service] 本地浏览器读会话失败，尝试共享 Redis: {ex.Message}");
            }
        }

        // 2) Mac 无头 / CDP 不可用 → 共享 Redis
        var (rc, ru) = await D115RedisSessionStore.ReadAsync();
        if (!string.IsNullOrWhiteSpace(rc) && !string.IsNullOrWhiteSpace(ru)) return (rc, ru);

        throw new InvalidOperationException(
            "115 登录不可用：本机 115Chrome(CDP) 无会话，且共享 Redis 无 d115:cookie。请确认引擎机（Mac）上带 --remote-debugging-port 的 115 浏览器已登录 115。");
    }

    /// <summary>从运行中的 115Chrome（port 的调试端口）读登录 Cookie 与 UA。D115Service 与 D115SessionRefreshService 共用。</summary>
    internal static async Task<(string cookie, string ua)> ReadSessionFromBrowserAsync(int port, CancellationToken ct = default)
    {
        var svc = new D115Service(port);
        using var ws = await svc.ConnectToWangpanPageAsync(ct);
        return await ReadCookieAndUaAsync(ws, ct);
    }

    /// <summary>探测本地 CDP（调试端口）是否可达。</summary>
    internal static async Task<bool> IsCdpAvailableAsync(int port, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            using var client = new HttpClient { Timeout = timeout };
            using var resp = await client.GetAsync($"http://127.0.0.1:{port}/json/version", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>确保自动化浏览器停在 115 页面（首次登录提示/会话失效后用）。无 page target 时经 /json/new 开新标签。</summary>
    internal static async Task EnsureWangpanPageAsync(int port, CancellationToken ct = default)
    {
        const string url = "https://115.com/";
        try
        {
            var svc = new D115Service(port);
            using var ws = await svc.ConnectToWangpanPageAsync(ct);
            await SendAsync(ws, "Page.enable", null, new Random().Next(1000, 99999), ct);
            await SendAsync(ws, "Page.navigate", new JObject { ["url"] = url }, new Random().Next(1000, 99999), ct);
        }
        catch
        {
            // 无 page target 时用调试协议直接开新标签（best-effort，失败下轮再试）
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{port}/json/new?{url}");
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                _ = await client.SendAsync(req, ct);
            }
            catch { /* 忽略 */ }
        }
    }

    /// <summary>列出 115 网盘文件。cid 传 0/根目录 id；limit 控制返回条数，offset 分页偏移。返回原始 JSON 文本。</summary>
    public async Task<string> ListFilesAsync(string cid = "0", int limit = 50, int offset = 0, CancellationToken ct = default)
    {
        var (cookie, ua) = await GetSessionAsync(ct);
        var url = $"https://webapi.115.com/files?aid=1&cid={WebUtility.UrlEncode(cid)}&o=user_ptime&asc=0&offset={offset}&show_dir=1&limit={limit}&format=json&fc_mix=0";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
        req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
        var resp = await _http.SendAsync(req, ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>
    /// 在 115 网盘内按关键字搜索文件（webapi.115.com/files/search，cookie+UA 即可，无需签名）。
    /// 返回解析后的结构化结果：文件名、可读路径（含父目录层级）、类型(1目录/0文件)、
    /// 大小(字节，目录为0)、创建/修改时间、文件id、父目录id。
    /// cid 为搜索起点目录，默认搜根目录（全盘）。
    /// </summary>
    public async Task<string> SearchFilesAsync(string keyword, string cid = "0", int limit = 500, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyword);
        var (cookie, ua) = await GetSessionAsync(ct);
        var url = $"https://webapi.115.com/files/search?aid=1&search_value={WebUtility.UrlEncode(keyword)}&cid={WebUtility.UrlEncode(cid)}&limit={limit}&format=json";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
        req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
        var resp = await _http.SendAsync(req, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);

        try
        {
            var root = JObject.Parse(json);
            // 搜索接口：目录/文件用 `cid` 表示「所在父目录」，文件另有 `fid`（自身id），目录自身 id 即 `cid`。
            // `n`文件名、`m`类型(1目录/0文件)、`s`大小(仅文件)、`t`/`te`/`tp`时间戳。
            var arr = root["data"] as JArray;
            var outList = new List<object>();
            var pathCache = new Dictionary<string, string>();
            if (arr != null)
            {
                foreach (var item in arr)
                {
                    var name = item["n"]?.ToString() ?? "";
                    var isDir = item["m"]?.Value<int>() == 1;
                    var parentCid = item["cid"]?.ToString() ?? "";
                    // 目录：自身 id = cid、路径取该目录；文件：自身 id = fid、路径取父目录 + 文件名
                    var ownId = isDir ? parentCid : (item["fid"]?.ToString() ?? "");
                    var folderPath = await ResolveFolderPathAsync(cookie, ua, parentCid, pathCache, ct);
                    var path = isDir ? folderPath : (folderPath.Length > 0 ? folderPath + "/" + name : name);
                    var size = isDir ? 0L : (item["s"]?.Value<long?>() ?? 0);
                    var te = item["te"]?.Value<long?>() ?? 0;      // 修改时间
                    var tp = item["tp"]?.Value<long?>() ?? 0;      // 创建时间（部分条目缺省）
                    outList.Add(new
                    {
                        name,
                        id = ownId,
                        parentCid,
                        type = isDir ? "dir" : "file",
                        size,
                        sizeText = !isDir ? FormatBytes(size) : "",
                        path,
                        created = tp,
                        createdText = FormatUnixTime(tp),
                        modified = te,
                        modifiedText = FormatUnixTime(te),
                        pickCode = item["pick_code"]?.ToString() ?? item["pc"]?.ToString() ?? ""
                    });
                }
            }
            return JsonConvert.SerializeObject(new SearchResultEnvelope { ok = true, keyword = keyword, count = outList.Count, results = outList });
        }
        catch (Exception)
        {
            // 搜索接口不可用/格式异常时回退到原始 JSON，供排查
            return json;
        }
    }

    /// <summary>
    /// 按番号搜索 115 网盘文件，并同时报告登录是否有效（State）。用于 Win 面板「搜索番号 + 验证登录」。
    /// 登录有效 = 115 返回 state==true（即使 0 条结果）；失效 = state false / HTTP 401/403。
    /// </summary>
    public async Task<D115SearchOutcome> SearchFilesWithStatusAsync(string keyword, string cid = "0", int limit = 50, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyword);
        var outcome = new D115SearchOutcome { Keyword = keyword };
        var (cookie, ua) = await GetSessionAsync(ct);

        var url = $"https://webapi.115.com/files/search?aid=1&search_value={WebUtility.UrlEncode(keyword)}&cid={WebUtility.UrlEncode(cid)}&limit={limit}&format=json";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
        req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
        var resp = await _http.SendAsync(req, ct);
        outcome.StatusCode = (int)resp.StatusCode;
        var raw = await resp.Content.ReadAsStringAsync(ct);
        outcome.Raw = raw.Length > 600 ? raw[..600] + "..." : raw;

        if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
        {
            outcome.LoginValid = false;
            outcome.Message = $"HTTP {outcome.StatusCode}：登录被拒绝";
            return outcome;
        }

        try
        {
            var root = JObject.Parse(raw);
            var state = root["state"];
            outcome.LoginValid = state == null || (state.Type == JTokenType.Boolean
                ? state.ToObject<bool>()
                : state.Value<long>() != 0);
            outcome.Errno = root["errno"]?.Value<long>();
            outcome.Message = root["msg"]?.ToString() ?? root["errmsg"]?.ToString() ?? "";

            if (outcome.LoginValid)
            {
                var arr = root["data"] as JArray;
                var pathCache = new Dictionary<string, string>();
                if (arr != null)
                {
                    foreach (var item in arr)
                    {
                        var name = item["n"]?.ToString() ?? "";
                        var isDir = item["m"]?.Value<int>() == 1;
                        var parentCid = item["cid"]?.ToString() ?? "";
                        var folderPath = await ResolveFolderPathAsync(cookie, ua, parentCid, pathCache, ct);
                        var path = isDir ? folderPath : (folderPath.Length > 0 ? folderPath + "/" + name : name);
                        var size = isDir ? 0L : (item["s"]?.Value<long?>() ?? 0);
                        outcome.Results.Add(new D115SearchHit { Name = name, Path = path, Size = size, IsDir = isDir });
                    }
                }
                outcome.Count = outcome.Results.Count;
            }
            else if (outcome.Message.Length == 0)
            {
                outcome.Message = "115 返回登录失效（state=false）";
            }
        }
        catch (Exception ex)
        {
            outcome.LoginValid = false;
            outcome.Message = $"解析失败：{ex.Message}";
        }
        return outcome;
    }

    public sealed class D115SearchHit
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public long Size { get; set; }
        public bool IsDir { get; set; }
    }

    public sealed class D115SearchOutcome
    {
        public string Keyword { get; set; } = "";
        public bool LoginValid { get; set; }
        public int StatusCode { get; set; }
        public long? Errno { get; set; }
        public string Message { get; set; } = "";
        public int Count { get; set; }
        public List<D115SearchHit> Results { get; set; } = new();
        public string Raw { get; set; } = "";
    }

    /// <summary>
    /// 把 115 目录 id 解析成可读路径（含层级，如「根目录 下 AV/动漫」）。空/0 表示根目录。
    /// 用 webapi.115.com/category/get 的 paths 数组（根目录名称会被剔除，只取实际层级）。
    /// 结果按 cid 缓存，避免同一批结果里多次重复请求。
    /// </summary>
    private async Task<string> ResolveFolderPathAsync(string cookie, string ua, string cid, Dictionary<string, string> cache, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(cid) || cid == "0") return "";
        if (cache.TryGetValue(cid, out var hit)) return hit;
        var path = "";
        try
        {
            var url = $"https://webapi.115.com/category/get?cid={WebUtility.UrlEncode(cid)}&format=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("User-Agent", ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
            var resp = await _http.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            var root = JObject.Parse(json);
            // paths 形如 [{"file_id":"根目录"}] 或 [{"file_id":"根目录"},{...}]
            var paths = root["paths"] as JArray;
            var names = new List<string>();
            if (paths != null)
            {
                foreach (var p in paths)
                {
                    var n = p["file_name"]?.ToString() ?? "";
                    if (n.Length > 0 && n != "根目录") names.Add(n);
                }
            }
            path = string.Join("/", names);
        }
        catch { /* 解析失败则回退为空路径 */ }
        cache[cid] = path;
        return path;
    }

    private static string FormatUnixTime(long secs) =>
        secs > 0 ? DateTimeOffset.FromUnixTimeSeconds(secs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "";

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "";
        var kb = 1024.0; var mb = kb * 1024; var gb = mb * 1024;
        return bytes >= gb ? (bytes / gb).ToString("0.##") + " GB"
             : bytes >= mb ? (bytes / mb).ToString("0.##") + " MB"
             : bytes >= kb ? (bytes / kb).ToString("0.##") + " KB"
             : bytes + " B";
    }

    private sealed class SearchResultEnvelope
    {
        public bool ok { get; set; }
        public string keyword { get; set; } = "";
        public int count { get; set; }
        public List<object> results { get; set; } = new();
    }

    /// <summary>
    /// 批量判断一组 AV 番号是否已存在于 115 网盘中。对每个番号用 webapi.115.com/files/search
    /// 搜索该番号，只要有一条结果的文件名里包含完整番号（忽略大小写）即视为存在。
    /// 复用一个 CDP 会话读取 Cookie/UA，再循环发 HTTP 搜索，避免为每个番号都重连浏览器。
    /// 返回「存在」的番号集合（原样保留大小写）。
    /// </summary>
    public async Task<List<string>> CheckCodesExistIn115Async(IEnumerable<string> codes, CancellationToken ct = default)
    {
        var list = codes?.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct().ToList() ?? new List<string>();
        if (list.Count == 0) return new List<string>();

        var (cookie, ua) = await GetSessionAsync(ct);
        var existing = new List<string>();
        foreach (var code in list)
        {
            var key = code.Trim().ToUpperInvariant();
            if (key.Length == 0) continue;
            var url = $"https://webapi.115.com/files/search?aid=1&search_value={WebUtility.UrlEncode(code)}&cid=0&limit=20&format=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("User-Agent", ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
            try
            {
                var resp = await _http.SendAsync(req, ct);
                var json = await resp.Content.ReadAsStringAsync(ct);
                var root = JObject.Parse(json);
                var arr = root["data"] as JArray;
                if (arr != null)
                {
                    // 文件名里含完整番号（忽略大小写、忽略分隔符差异）即判存在
                    var hit = arr.Any(it =>
                    {
                        var n = (it["n"]?.ToString() ?? "").ToUpperInvariant();
                        return n.Length > 0 && (n.Contains(key) || n.Replace("-", "").Contains(key.Replace("-", "")));
                    });
                    if (hit) existing.Add(code);
                }
            }
            catch { /* 单次搜索失败当作不存在，继续下一个 */ }
        }
        return existing;
    }

    // ---------- 目录递归扫描（根目录 av 文件夹下所有 AV，供 Redis avfiles 索引同步） ----------

    /// <summary>115 /files 列表里的一页条目。目录没有 fid（目录自身 id 在 cid/c），文件有 fid。</summary>
    public sealed class D115FolderItem
    {
        public string Name { get; set; } = "";
        public string Id { get; set; } = "";
        public bool IsDir { get; set; }
        public long Size { get; set; }
    }

    public sealed class D115FolderPage
    {
        public List<D115FolderItem> Items { get; set; } = new();
        /// <summary>接口本页实际返回的原始条目数（含因字段异常被跳过的条目），分页 offset 必须按它前进。</summary>
        public int RawCount { get; set; }
        public int Total { get; set; }
    }

    public sealed class D115ScanFile
    {
        public string Id { get; set; } = "";
        public string FileName { get; set; } = "";
        public long FileSize { get; set; }
        public string FolderPath { get; set; } = "";
    }

    private static long ReadLong(JToken? token)
    {
        if (token == null) return 0;
        if (token.Type == JTokenType.Integer) return token.Value<long>();
        if (token.Type == JTokenType.Float) return (long)token.Value<double>();
        if (token.Type == JTokenType.String) return long.TryParse(token.ToString(), out var v) ? v : 0;
        return 0;
    }

    private static bool IsStateOk(JObject root)
    {
        var state = root["state"];
        if (state == null) return true;
        return state.Type == JTokenType.Boolean ? state.ToObject<bool>() : state.Value<long>() != 0;
    }

    /// <summary>
    /// 列出 115 指定目录的一页（复用调用方已取得的 cookie/ua，避免逐页重连浏览器）。
    /// 登录失效/HTTP 错误/返回异常直接抛异常，供上层判定扫描失败并保留旧索引。
    /// </summary>
    private async Task<D115FolderPage> ListFolderPageAsync(
        string cid, int offset, int limit, string cookie, string ua, CancellationToken ct)
    {
        var url = $"https://webapi.115.com/files?aid=1&cid={WebUtility.UrlEncode(cid)}&o=user_ptime&asc=0&offset={offset}&show_dir=1&limit={limit}&format=json&fc_mix=0";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
        req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
        using var resp = await _scanHttp.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
            throw new InvalidOperationException($"115 登录被拒绝（HTTP {(int)resp.StatusCode}）");

        var json = await resp.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("115 目录接口返回空响应");
        var root = JObject.Parse(json);
        if (!IsStateOk(root))
        {
            var msg = root["error"]?.ToString();
            if (string.IsNullOrEmpty(msg)) msg = root["msg"]?.ToString();
            if (string.IsNullOrEmpty(msg)) msg = root["errmsg"]?.ToString();
            if (string.IsNullOrEmpty(msg)) msg = "115 登录失效或接口错误";
            throw new InvalidOperationException(msg);
        }

        var page = new D115FolderPage
        {
            Total = (int)Math.Min(int.MaxValue, ReadLong(root["count"]))
        };
        var arr = root["data"] as JArray;
        page.RawCount = arr?.Count ?? 0;
        if (arr != null)
        {
            foreach (var item in arr)
            {
                var name = item["n"]?.ToString() ?? "";
                var fid = item["fid"]?.ToString();
                if (string.IsNullOrEmpty(fid)) fid = item["f"]?.ToString();
                var m = ReadLong(item["m"]);
                var ownCid = item["cid"]?.ToString();
                if (string.IsNullOrEmpty(ownCid)) ownCid = item["c"]?.ToString();
                var isDir = m == 1 || string.IsNullOrEmpty(fid);
                var id = isDir ? (ownCid ?? "") : fid!;
                if (name.Length == 0 || id.Length == 0) continue;
                page.Items.Add(new D115FolderItem
                {
                    Name = name,
                    Id = id,
                    IsDir = isDir,
                    Size = isDir ? 0 : ReadLong(item["s"])
                });
            }
        }
        return page;
    }

    /// <summary>
    /// 递归扫描 115 根目录下指定名字（默认 av，大小写不敏感）的文件夹内所有视频文件。
    /// 任一分页/请求失败直接抛异常（上层保留 Redis 旧数据）。
    /// </summary>
    public async Task<List<D115ScanFile>> ScanRootFolderAsync(
        string rootFolderName = "av", Action<string>? progress = null, CancellationToken ct = default)
    {
        var (cookie, ua) = await GetSessionAsync(ct);

        // 1) 在根目录找 av 文件夹
        string? rootId = null;
        var rootActualName = rootFolderName;
        var offset = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await ListFolderPageAsync("0", offset, 1000, cookie, ua, ct);
            if (page.RawCount == 0)
            {
                if (page.Total > offset)
                    throw new InvalidOperationException($"115 根目录分页不完整：offset={offset}，接口总数={page.Total}");
                break;
            }
            var hit = page.Items.FirstOrDefault(i => i.IsDir &&
                string.Equals(i.Name.Trim(), rootFolderName, StringComparison.OrdinalIgnoreCase));
            if (hit != null)
            {
                rootId = hit.Id;
                rootActualName = hit.Name;
                break;
            }
            offset += page.RawCount;
            if (page.Total > 0 && offset >= page.Total) break;
        }
        if (string.IsNullOrEmpty(rootId))
            throw new InvalidOperationException($"115 根目录未找到「{rootFolderName}」文件夹");

        progress?.Invoke($"找到根目录文件夹「{rootActualName}」({rootId})，开始递归扫描");

        // 2) DFS 递归遍历
        var result = new List<D115ScanFile>();
        var seenFileIds = new HashSet<string>(StringComparer.Ordinal);
        var visitedFolders = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<(string Cid, string Path)>();
        stack.Push((rootId, rootActualName));
        var folderCount = 0;

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (cid, folderPath) = stack.Pop();
            if (!visitedFolders.Add(cid)) continue;
            folderCount++;

            var off = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = await ListFolderPageAsync(cid, off, 1000, cookie, ua, ct);
                if (page.RawCount == 0)
                {
                    if (page.Total > off)
                        throw new InvalidOperationException($"115 目录 {folderPath} 分页不完整：offset={off}，接口总数={page.Total}，停止更新并保留旧索引");
                    break;
                }

                foreach (var item in page.Items)
                {
                    if (item.IsDir)
                    {
                        stack.Push((item.Id, folderPath + "/" + item.Name));
                        continue;
                    }
                    if (!AvFileCode.IsVideoFile(item.Name)) continue;
                    if (!seenFileIds.Add(item.Id)) continue;
                    result.Add(new D115ScanFile
                    {
                        Id = item.Id,
                        FileName = item.Name,
                        FileSize = item.Size,
                        FolderPath = folderPath
                    });
                }

                off += page.RawCount;
                if (page.Total > 0)
                {
                    if (off >= page.Total) break;
                }
                else if (page.RawCount < 1000)
                {
                    break;
                }

                if (off % 5000 == 0)
                    progress?.Invoke($"已遍历 {folderCount} 个目录，累计 {result.Count} 个视频（{folderPath} {off}/{page.Total}）");
                await Task.Delay(80, ct);
            }
        }

        progress?.Invoke($"「{rootActualName}」扫描完成：{folderCount} 个目录，{result.Count} 个视频文件");
        return result;
    }

    /// <summary>
    /// 探测当前能否取得 115 会话（供 UI 显示登录可用性）。不抛异常，返回 JSON 字符串：
    /// { ok, cookieLength, userAgentLength } 或 { ok:false, msg }。
    /// </summary>
    public async Task<string> CheckSessionAsync(CancellationToken ct = default)
    {
        try
        {
            var (cookie, ua) = await GetSessionAsync(ct);
            // 真正向 115 校验一次登录态（仅 cookie 存在不代表有效，过期时 /files 会返回 errNo=990001）
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://webapi.115.com/files?aid=1&cid=0&limit=1&format=json");
                req.Headers.TryAddWithoutValidation("Cookie", cookie);
                req.Headers.TryAddWithoutValidation("User-Agent", ua);
                req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var root = JObject.Parse(body);
                var state = root["state"];
                var ok = state != null && (state.Type == JTokenType.Boolean ? state.ToObject<bool>() : state.Value<long>() != 0);
                if (!ok)
                {
                    var msg = root["error"]?.ToString() ?? root["error_msg"]?.ToString() ?? root["msg"]?.ToString() ?? "115 登录已失效，请重新登录/上传最新 Cookie";
                    return JsonConvert.SerializeObject(new { ok = false, cookieLength = cookie.Length, userAgentLength = ua.Length, msg });
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* 网络异常不否定本地会话，保持原行为 */ }
            return JsonConvert.SerializeObject(new { ok = true, cookieLength = cookie.Length, userAgentLength = ua.Length });
        }
        catch (Exception ex)
        {
            return JsonConvert.SerializeObject(new { ok = false, msg = ex.Message });
        }
    }

    /// <summary>
    /// 列出 115 离线（云下载）任务。cid 为离线目录 id，默认根；limit 控制条数。
    /// 返回结构化任务列表 JSON：name 名称、type 目录/文件、size 大小、sizeText 格式化大小、
    /// status/ecs 原始状态码、progress 进度(0-100，115 给 size_done 时才有)、pickCode（文件可下载）、
    /// time/timeText、raw 原始字段（115 lixian 字段不稳定，宽松解析宁保留 raw 不丢信息）。
    /// </summary>
    public async Task<string> GetOfflineTasksAsync(string cid = "0", int limit = 50, CancellationToken ct = default)
    {
        // 真实端点（从 115 云下载页抓包确认）：clouddownload.115.com/web/?ac=task_lists，
        // stat=0 = 全部状态（正在下载/失败/完成）。webapi.115.com/lixian 不是本会话可用的列表端点（会返 HTML 错页）。
        try
        {
            var (cookie, ua) = await GetSessionAsync(ct);
            var pageSize = Math.Max(1, Math.Min(200, limit));
            var url = $"https://clouddownload.115.com/web/?ac=task_lists&page=1&page_size={pageSize}&stat=0&format=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("User-Agent", ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
            using var resp = await _http.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);

            var root = JObject.Parse(json);
            var state = root["state"];
            if (state != null && (state.Type == JTokenType.Boolean ? !state.ToObject<bool>() : state.Value<long>() == 0))
            {
                return json; // 登录失效/错误原样回传
            }
            var arr = root["tasks"] as JArray ?? new JArray();
            var outList = new List<object>();
            foreach (var item in arr)
            {
                var name = item["name"]?.ToString() ?? "";
                var size = item["size"]?.Value<long?>() ?? 0;
                // task_lists 直接给 0-100 进度（percentDone），不必再从 size_done/size 推
                var progress = item["percentDone"]?.Value<int?>() ?? 0;
                var pickCode = item["pick_code"]?.ToString() ?? item["pc"]?.ToString() ?? "";
                var status = item["stat"]?.Value<long?>();
                var addTime = item["add_time"]?.Value<long?>();
                var lastUpdate = item["last_update"]?.Value<long?>();
                var time = addTime ?? lastUpdate ?? 0;
                outList.Add(new
                {
                    name,
                    id = item["file_id"]?.ToString() ?? item["cid"]?.ToString() ?? "",
                    type = "file",
                    size,
                    sizeText = size > 0 ? FormatBytes(size) : "",
                    status,
                    ecs = item["ecs"]?.Value<long?>(),
                    percentDone = progress,
                    progress,
                    pickCode,
                    time,
                    timeText = FormatUnixTime(time),
                    raw = item.ToString(Formatting.None)
                });
            }
            return JsonConvert.SerializeObject(new OfflineTasksEnvelope
            {
                ok = true,
                count = outList.Count,
                total = root["count"]?.Value<long?>() ?? outList.Count,
                tasks = outList,
                raw = json
            });
        }
        catch (Exception)
        {
            // 结构解析失败时不再回传 HTML 错页，回一个明确的失败信封
            return JsonConvert.SerializeObject(new { ok = false, msg = "解析 115 离线任务列表失败" });
        }
    }

    public sealed class D115CloudFolderItem
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool IsDir { get; set; }
        public long Size { get; set; }
        public long Time { get; set; }
    }

    /// <summary>
    /// 读取 115 网盘根目录「云下载」文件夹的顶层内容（文件或文件夹）——即 115 客户端「云下载」中展示的条目。
    /// 与 clouddownload task_lists 历史任务列表不同：只包含当前仍在「云下载」文件夹里的条目。
    /// </summary>
    public async Task<List<D115CloudFolderItem>> ListCloudDownloadFolderAsync(CancellationToken ct = default)
    {
        var (cookie, ua) = await GetSessionAsync(ct);

        async Task<(JArray Data, long Count)> FetchPageAsync(string cid, int offset, int limit)
        {
            var url = $"https://webapi.115.com/files?aid=1&cid={WebUtility.UrlEncode(cid)}&o=user_ptime&asc=0&offset={offset}&show_dir=1&limit={limit}&format=json&fc_mix=0";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("User-Agent", ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
            using var resp = await _scanHttp.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                throw new InvalidOperationException($"115 登录被拒绝（HTTP {(int)resp.StatusCode}）");
            var json = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(json)) throw new InvalidOperationException("115 目录接口返回空响应");
            var root = JObject.Parse(json);
            if (!IsStateOk(root))
            {
                var msg = root["error"]?.ToString();
                if (string.IsNullOrEmpty(msg)) msg = root["msg"]?.ToString();
                if (string.IsNullOrEmpty(msg)) msg = root["errmsg"]?.ToString();
                if (string.IsNullOrEmpty(msg)) msg = "115 登录失效或接口错误";
                throw new InvalidOperationException(msg);
            }
            return (root["data"] as JArray ?? new JArray(), ReadLong(root["count"]));
        }

        // 1) 根目录找「云下载」文件夹
        string? folderId = null;
        var offset = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (data, count) = await FetchPageAsync("0", offset, 200);
            if (data.Count == 0) break;
            foreach (var item in data)
            {
                var name = (item["n"]?.ToString() ?? "").Trim();
                if (ReadLong(item["m"]) == 1 && string.Equals(name, "云下载", StringComparison.Ordinal))
                {
                    folderId = item["cid"]?.ToString() ?? item["c"]?.ToString();
                    break;
                }
            }
            if (!string.IsNullOrEmpty(folderId)) break;
            offset += data.Count;
            if (count > 0 && offset >= count) break;
        }
        if (string.IsNullOrEmpty(folderId)) throw new InvalidOperationException("115 根目录未找到「云下载」文件夹");

        // 2) 列出云下载文件夹顶层内容（文件或文件夹）
        var result = new List<D115CloudFolderItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        offset = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (data, count) = await FetchPageAsync(folderId, offset, 500);
            if (data.Count == 0) break;
            foreach (var item in data)
            {
                var name = (item["n"]?.ToString() ?? "").Trim();
                if (name.Length == 0) continue;
                var isDir = ReadLong(item["m"]) == 1;
                var id = item["fid"]?.ToString();
                if (string.IsNullOrEmpty(id)) id = item["c"]?.ToString();
                if (string.IsNullOrEmpty(id)) id = item["cid"]?.ToString();
                if (string.IsNullOrEmpty(id)) id = item["pc"]?.ToString();
                if (string.IsNullOrEmpty(id)) id = "name:" + name;
                if (!seen.Add(id)) continue;
                var time = ReadLong(item["te"]);
                if (time <= 0) time = ReadLong(item["tp"]);
                if (time <= 0) time = ReadLong(item["t"]);
                result.Add(new D115CloudFolderItem
                {
                    Id = id,
                    Name = name,
                    IsDir = isDir,
                    Size = isDir ? 0 : ReadLong(item["s"]),
                    Time = time
                });
            }
            offset += data.Count;
            if (count > 0 && offset >= count) break;
            if (data.Count < 500) break;
        }
        return result;
    }

    public sealed class D115CloudTask
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public string InfoHash { get; set; } = "";
        public string FileId { get; set; } = "";
        public long Size { get; set; }
        public double Percent { get; set; }
        public string DisplayStatus { get; set; } = "";
        public string StatusText { get; set; } = "";
        public long AddTime { get; set; }
        public long LastUpdate { get; set; }
    }

    /// <summary>
    /// 分页读取全部 115 云下载（离线任务）列表（stat=0 全部状态，含已完成/失败）。
    /// 供「云下载本地状态」与本地云下载目录比对使用。
    /// </summary>
    public async Task<List<D115CloudTask>> ListAllCloudTasksAsync(CancellationToken ct = default)
    {
        var (cookie, ua) = await GetSessionAsync(ct);
        var result = new List<D115CloudTask>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        const int pageSize = 200;
        for (var page = 1; page <= 100; page++)
        {
            ct.ThrowIfCancellationRequested();
            var url = $"https://clouddownload.115.com/web/?ac=task_lists&page={page}&page_size={pageSize}&stat=0&format=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("User-Agent", ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
            using var resp = await _http.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            var root = JObject.Parse(json);
            var state = root["state"];
            if (state != null && (state.Type == JTokenType.Boolean ? !state.ToObject<bool>() : state.Value<long>() == 0))
            {
                var err = root["error_msg"]?.ToString() ?? root["msg"]?.ToString() ?? root["error"]?.ToString() ?? "115 登录已失效";
                throw new InvalidOperationException($"读取 115 云下载任务失败：{err}");
            }
            var arr = root["tasks"] as JArray ?? new JArray();
            if (arr.Count == 0) break;
            foreach (var item in arr)
            {
                var name = (item["name"]?.ToString() ?? "").Trim();
                if (name.Length == 0) continue;
                var hash = item["info_hash"]?.ToString() ?? "";
                var fileId = item["file_id"]?.ToString() ?? item["cid"]?.ToString() ?? "";
                var key = !string.IsNullOrEmpty(hash) ? hash : (!string.IsNullOrEmpty(fileId) ? fileId : "name:" + name);
                if (!keys.Add(key)) key = key + "#" + Guid.NewGuid().ToString("N")[..6];
                keys.Add(key);
                var pctToken = item["percentDone"];
                var pct = pctToken == null ? 0d : (pctToken.Type == JTokenType.Float ? pctToken.Value<double>() : ReadLong(pctToken));
                result.Add(new D115CloudTask
                {
                    Key = key,
                    Name = name,
                    InfoHash = hash,
                    FileId = fileId,
                    Size = ReadLong(item["size"]),
                    Percent = pct,
                    DisplayStatus = item["display_status"]?.ToString() ?? "",
                    StatusText = item["status_text"]?.ToString() ?? "",
                    AddTime = ReadLong(item["add_time"]),
                    LastUpdate = ReadLong(item["last_update"])
                });
            }
            var total = ReadLong(root["count"]);
            if (arr.Count < pageSize) break;
            if (total > 0 && page * pageSize >= total) break;
            await Task.Delay(60, ct);
        }
        return result;
    }

    /// <summary>
    /// 扫描 115 云下载（离线任务）列表中的视频文件名：按任务列表分页读取（stat=0 全部状态），
    /// 供 AvFileSyncService 写入 avfiles 索引（source=115），让「已在115 / 去115」也覆盖云下载任务。
    /// </summary>
    public async Task<List<D115ScanFile>> ScanOfflineTasksAsync(Action<string>? progress = null, CancellationToken ct = default)
    {
        var (cookie, ua) = await GetSessionAsync(ct);
        var result = new List<D115ScanFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        const int pageSize = 200;
        long seenRaw = 0;
        long reportedTotal = 0;
        var completed = false;
        for (var page = 1; page <= 200; page++)
        {
            ct.ThrowIfCancellationRequested();
            var url = $"https://clouddownload.115.com/web/?ac=task_lists&page={page}&page_size={pageSize}&stat=0&format=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("User-Agent", ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
            using var resp = await _http.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            var root = JObject.Parse(json);
            var state = root["state"];
            if (state != null && (state.Type == JTokenType.Boolean ? !state.ToObject<bool>() : state.Value<long>() == 0))
            {
                var err = root["error_msg"]?.ToString() ?? root["msg"]?.ToString() ?? root["error"]?.ToString() ?? "115 登录已失效";
                throw new InvalidOperationException($"读取 115 云下载任务失败：{err}");
            }
            var arr = root["tasks"] as JArray ?? new JArray();
            reportedTotal = ReadLong(root["count"]);
            if (arr.Count == 0)
            {
                if (reportedTotal > seenRaw)
                    throw new InvalidOperationException($"115 云下载任务分页不完整：已读取 {seenRaw}/{reportedTotal}");
                completed = true;
                break;
            }
            seenRaw += arr.Count;
            foreach (var item in arr)
            {
                var name = item["name"]?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(name) || !AvFileCode.IsVideoFile(name)) continue;
                var rawId = item["file_id"]?.ToString();
                if (string.IsNullOrWhiteSpace(rawId)) rawId = item["cid"]?.ToString();
                if (string.IsNullOrWhiteSpace(rawId)) rawId = item["pick_code"]?.ToString();
                if (string.IsNullOrWhiteSpace(rawId)) rawId = item["pc"]?.ToString();
                var id = string.IsNullOrWhiteSpace(rawId) ? "clouddownload:" + name : "clouddownload:" + rawId;
                if (!seen.Add(id)) continue;
                var size = item["size"]?.Value<long?>() ?? 0;
                result.Add(new D115ScanFile
                {
                    Id = id,
                    FileName = name,
                    FileSize = size,
                    FolderPath = "115云下载"
                });
            }
            progress?.Invoke($"云下载任务第 {page} 页：累计 {result.Count} 个视频");
            if (arr.Count < pageSize)
            {
                if (reportedTotal > seenRaw)
                    throw new InvalidOperationException($"115 云下载任务分页提前结束：已读取 {seenRaw}/{reportedTotal}");
                completed = true;
                break;
            }
            if (reportedTotal > 0 && seenRaw >= reportedTotal)
            {
                completed = true;
                break;
            }
            await Task.Delay(100, ct);
        }
        if (!completed && (reportedTotal == 0 || seenRaw < reportedTotal))
            throw new InvalidOperationException($"115 云下载任务超过分页上限或结果不完整：已读取 {seenRaw}/{reportedTotal}");
        return result;
    }

    /// <summary>
    /// 取文件下载直链（webapi.115.com/files/download，web 登录态 + UA，无签名端点）。
    /// 返回 D115DownloadInfo：Ok、Url（可让浏览器/下载器直接拉取）、FileName、Size、Msg、Errno、Raw。
    /// 若 115 返回 990001 等签名类错误，会在 Msg 给出明确提示（届时需改走页面内生成签名）。
    /// </summary>
    public async Task<D115DownloadInfo> ResolveDownloadUrlAsync(string pickCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pickCode))
            return new D115DownloadInfo { Ok = false, Msg = "pickCode is required" };

        // 在引擎 115Browser（已登录）的页面上下文里发起真实请求：服务端带 cookie 直连会被 115 判
        // 「参数错误(200900)」掩盖真因，而页面上下文能拿到 115 的真实答复：
        //   大文件 → { state:false, msg:"文件大小超出限制，请使用115电脑端下载", msg_code:50028 }
        //   小文件 → { state:true, data:{ file_url:... } }
        try
        {
            using var ws = await ConnectToWangpanPageAsync(ct);
            var url = "https://webapi.115.com/files/download?pickcode=" + WebUtility.UrlEncode(pickCode);
            var expr = "(async()=>{try{const r=await fetch(" + JsStr(url) + ",{credentials:'include'});const t=await r.text();return JSON.stringify({status:r.status,body:t});}catch(e){return JSON.stringify({err:e.name+':'+e.message});}})()";
            var raw = await EvalAwaitAsync(ws, expr, ct);
            var val = raw?["result"]?["value"]?.ToString();
            if (string.IsNullOrWhiteSpace(val))
                return new D115DownloadInfo { Ok = false, Msg = "115 浏览器未返回下载接口响应（页面上下文异常）" };

            var wrap = JObject.Parse(val);
            if (wrap["err"] != null)
                return new D115DownloadInfo { Ok = false, Msg = $"115 浏览器发起下载请求失败：{wrap["err"]}" };
            return ParseDownloadInfo(wrap["body"]?.ToString() ?? "");
        }
        catch (Exception ex)
        {
            return new D115DownloadInfo { Ok = false, Msg = "取下载链接异常：" + ex.Message };
        }
    }

    private static D115DownloadInfo ParseDownloadInfo(string json)
    {
        try
        {
            var root = JObject.Parse(json);
            var state = root["state"];
            var ok = state != null && (state.Type == JTokenType.Boolean ? state.ToObject<bool>() : state.Value<long>() != 0);
            // 115 的 data 可能是对象或数组（批量时），统一取首对象
            var data = root["data"];
            if (data is JArray dArr && dArr.Count > 0) data = dArr[0];
            var url = data?["file_url"]?.ToString() ?? data?["url"]?.ToString() ?? "";
            var name = data?["file_name"]?.ToString() ?? "";
            var size = data?["file_size"]?.Value<long?>();
            var errno = root["errno"]?.Value<long?>();
            var msg = root["msg"]?.ToString() ?? root["errmsg"]?.ToString() ?? "";
            if (!ok && errno == 990001) msg = $"115 需要签名（errno=990001）：{msg}";
            return new D115DownloadInfo
            {
                Ok = ok && !string.IsNullOrWhiteSpace(url),
                Url = url,
                FileName = name,
                Size = size,
                Msg = msg,
                Errno = errno,
                Raw = json
            };
        }
        catch
        {
            return new D115DownloadInfo { Ok = false, Msg = "下载接口返回非 JSON", Raw = json };
        }
    }

    /// <summary>115 文件下载直链信息。</summary>
    public sealed class D115DownloadInfo
    {
        public bool Ok { get; set; }
        public string? Url { get; set; }
        public string? FileName { get; set; }
        public long? Size { get; set; }
        public string? Msg { get; set; }
        public long? Errno { get; set; }
        public string? Raw { get; set; }
    }

    private sealed class OfflineTasksEnvelope
    {
        public bool ok { get; set; }
        public int count { get; set; }
        public long? total { get; set; }
        public List<object> tasks { get; set; } = new();
        public string raw { get; set; } = "";
    }

    // ---------- CDP 底层 ----------


    private async Task<ClientWebSocket> ConnectToWangpanPageAsync(CancellationToken ct, int maxAttempts = 60)
    {
        var page = await FindWangpanTargetAsync(ct, maxAttempts);
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(page["webSocketDebuggerUrl"]!.ToString()), ct);
        await SendAsync(ws, "Runtime.enable", null, 1, ct);
        return ws;
    }

    private static async Task<(string cookie, string ua)> ReadCookieAndUaAsync(ClientWebSocket ws, CancellationToken ct)
    {
        await SendAsync(ws, "Network.enable", null, 2, ct);
        var getCk = await CdpAsync(ws, "Network.getCookies", new JObject
        {
            ["urls"] = new JArray("https://www.115.com/", "https://passport.115.com/", "https://115.com/", "https://web.115.com/")
        }, 3, ct);
        var parts = (getCk?["cookies"] as JArray)
            ?.Select(c => $"{c["name"]}={c["value"]}")
            .Where(s => s.Split('=').Length >= 2) ?? Array.Empty<string>();
        var cookie = string.Join("; ", parts);
        var uaEval = await EvalAsync(ws, "navigator.userAgent", ct);
        var ua = uaEval?["result"]?["value"]?.ToString() ?? "";
        return (cookie, ua);
    }

    // ---------- CDP 工具 ----------

    private static async Task<JObject?> EvalAsync(ClientWebSocket ws, string expr, CancellationToken ct)
    {
        return await CdpAsync(ws, "Runtime.evaluate", new JObject { ["expression"] = expr, ["returnByValue"] = true }, new Random().Next(1000, 99999), ct);
    }

    /// <summary>求值并等待异步表达式（async IIFE 需 awaitPromise:true，否则拿不到结果）。</summary>
    private static async Task<JObject?> EvalAwaitAsync(ClientWebSocket ws, string expr, CancellationToken ct)
    {
        return await CdpAsync(ws, "Runtime.evaluate", new JObject { ["expression"] = expr, ["returnByValue"] = true, ["awaitPromise"] = true }, new Random().Next(1000, 99999), ct);
    }

    private static async Task SendAsync(ClientWebSocket ws, string method, object? parameters, int id, CancellationToken ct)
    {
        var msg = new JObject { ["id"] = id, ["method"] = method, ["params"] = parameters != null ? JObject.FromObject(parameters) : new JObject() };
        var payload = Encoding.UTF8.GetBytes(msg.ToString());
        await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, ct);
    }

    private static async Task<JObject?> CdpAsync(ClientWebSocket ws, string method, JObject? parameters, int id, CancellationToken ct)
    {
        await SendAsync(ws, method, parameters, id, ct);
        var buffer = new byte[1024 * 2048];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            try { do { res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct); ms.Write(buffer, 0, res.Count); } while (!res.EndOfMessage); }
            catch { return null; }
            var obj = Parse(Encoding.UTF8.GetString(ms.ToArray()));
            if (obj?["id"]?.Value<int>() == id) return obj["result"] as JObject;
        }
    }

    private static JObject? Parse(string s) { try { return JObject.Parse(s); } catch { return null; } }

    private static string JsStr(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "\\r").Replace("\n", "\\n") + "'";

    private async Task<JObject> FindWangpanTargetAsync(CancellationToken ct, int maxAttempts = 60)
    {
        for (var i = 0; i < maxAttempts; i++)
        {
            try
            {
                var list = await _http.GetStringAsync($"http://127.0.0.1:{_port}/json/list", ct);
                var arr = JArray.Parse(list);
                var p = (JObject?)arr.FirstOrDefault(t => t["type"]?.ToString() == "page" && (t["url"]?.ToString() ?? "").Contains("wangpan"))
                     ?? (JObject?)arr.FirstOrDefault(t => t["type"]?.ToString() == "page" && ((t["url"]?.ToString() ?? "").Contains("115.com") || (t["url"]?.ToString() ?? "").Contains("web.115.com")));
                if (p != null) return p;
            }
            catch { }
            await Task.Delay(500, ct);
        }
        throw new InvalidOperationException("未找到 115 页面 target：请确认带 --remote-debugging-port 的浏览器已打开 https://115.com/ 并已登录。");
    }
}
