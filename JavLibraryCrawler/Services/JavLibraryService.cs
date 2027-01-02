using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using JavLibraryCrawler.Models;

namespace JavLibraryCrawler.Services;

public class JavLibraryService : ISourceFetcher
{
    private const string SiteUrl = "https://www.javlibrary.com/cn";

    // ISourceFetcher 元数据
    public string SourceKey => "javlibrary";
    public int SiteId => 0;
    public string BaseUrl => SiteUrl;
    private readonly RedisCacheService _redisCache;
    private readonly DatabaseService _databaseService;
    private readonly ILogger<JavLibraryService> _logger;
    private readonly FlareSolverrClient _flareSolverr;
    private readonly BuiltinBrowserFetcher _builtin;
    private DateTime _skipRefreshWaitUntilUtc = DateTime.MinValue;

    public JavLibraryService(RedisCacheService redisCache, DatabaseService databaseService, IHttpClientFactory httpClientFactory, ILogger<JavLibraryService> logger)
    {
        _redisCache = redisCache;
        _databaseService = databaseService;
        _logger = logger;
        _flareSolverr = new FlareSolverrClient(httpClientFactory, logger);
        _builtin = BuiltinBrowserFetcher.GetShared(logger);
    }

    private string GetDefaultUserAgent()
    {
        return "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
    }

    private HttpClient CreateHttpClient(string? userAgent, Dictionary<string, string>? cookies)
    {
        var handler = new SocketsHttpHandler
        {
            CookieContainer = new CookieContainer(),
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        // JavLibrary 的 IPv6 在此网络不可达；强制 IPv4，直连（带 FlareSolverr 回写的 cookie）才能正常快速返回
        handler.ConnectCallback = async (ctx, ct) =>
        {
            var addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, AddressFamily.InterNetwork, ct);
            var ip = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.First();
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(ip, ctx.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        };

        if (cookies != null)
        {
            foreach (var cookie in cookies)
            {
                handler.CookieContainer.Add(new Uri(SiteUrl), new Cookie(cookie.Key, cookie.Value));
            }
        }

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent ?? GetDefaultUserAgent());
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");

        return client;
    }

    private async Task<(string html, Dictionary<string, string>? cookies, string? userAgent)> FetchUrl(string url, CancellationToken ct = default)
    {
        _logger.LogInformation("Fetching: {Url}", url);

        var steps = CrawlerSetting.JavLibrarySteps ?? Array.Empty<SourceFetchStep>();
        var directAskedForRefresh = false;
        for (var i = 0; i < steps.Length && i < 3; i++)
        {
            var step = steps[i];
            if (step == SourceFetchStep.Fail)
            {
                if (directAskedForRefresh)
                {
                    var recovered = await TryRetryAfterExtensionRefreshAsync(url, ct);
                    if (recovered != null) return recovered.Value;
                }
                throw new InvalidOperationException($"JavLibrary 抓取策略优先级 {i + 1} 为「失败」，停止抓取（{url}）");
            }

            try
            {
                if (step == SourceFetchStep.Direct)
                {
                    _logger.LogInformation("JavLibrary 优先级 {Step}/3：直连 {Url}", i + 1, url);
                    return await FetchDirectAsync(url, ct);
                }
                if (step == SourceFetchStep.FlareSolverr)
                {
                    _logger.LogInformation("JavLibrary 优先级 {Step}/3：FlareSolverr {Url}", i + 1, url);
                    return await FetchWithFlareSolverr(url, ct: ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "JavLibrary 优先级 {Step}/3 失败，继续下一优先级", i + 1);
                if (step == SourceFetchStep.Direct && _redisCache.GetJavLibrarySessionInfo().RefreshRequested)
                    directAskedForRefresh = true;
            }
        }

        throw new InvalidOperationException("JavLibrary 所有抓取优先级均失败");
    }

    /// <summary>
    /// 直连 403/Challenge 后服务端会清会话并写 refresh-requested；本地 Chrome 扩展通常会在
    /// 30 秒内后台刷新并上传新 cf_clearance。这里等待新会话恢复并重试当前 URL，避免旧任务
    /// 在扩展尚未刷新时把剩余页面瞬间全部判失败。若扩展未运行则最多等 45 秒并进入 5 分钟冷却。
    /// </summary>
    private async Task<(string html, Dictionary<string, string>? cookies, string? userAgent)?> TryRetryAfterExtensionRefreshAsync(
        string url, CancellationToken ct)
    {
        if (DateTime.UtcNow < _skipRefreshWaitUntilUtc)
        {
            _logger.LogInformation("JavLibrary 刷新等待处于冷却期，跳过等待并快速失败：{Url}", url);
            return null;
        }

        var deadline = DateTime.UtcNow.AddSeconds(45);
        var retry = 0;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var session = _redisCache.GetJavLibrarySessionInfo();
            if (session.HasCookie && session.HasUserAgent && !session.NeedsRefresh && !session.RefreshRequested)
            {
                retry++;
                _logger.LogInformation("检测到 Chrome 扩展已上传新 JavLibrary 会话，重试当前 URL（第 {Retry} 次）：{Url}", retry, url);
                try
                {
                    return await FetchDirectAsync(url, ct);
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogWarning(ex, "新 JavLibrary 会话重试仍失败：{Url}", url);
                    if (!_redisCache.GetJavLibrarySessionInfo().RefreshRequested)
                        return null;
                    // 重试再次清除会话并写 refresh-requested：若仍在总等待预算内，继续等扩展下一次刷新。
                }
            }
            await Task.Delay(1000, ct);
        }

        _skipRefreshWaitUntilUtc = DateTime.UtcNow.AddMinutes(5);
        _logger.LogWarning(
            "等待 JavLibrary Chrome 扩展刷新会话超时（45 秒），本 URL 快速失败；5 分钟内不再逐页等待：{Url}",
            url);
        return null;
    }

    private async Task<(string html, Dictionary<string, string>? cookies, string? userAgent)> FetchDirectAsync(string url, CancellationToken ct)
    {
        // 直连：使用 Redis 中缓存的 cookie/UA
        var cachedUserAgent = _redisCache.GetUserAgent();
        var cachedCookie = _redisCache.GetCookie();
        Dictionary<string, string>? cookies = null;
        string? userAgent = cachedUserAgent;
        if (!string.IsNullOrEmpty(cachedCookie))
            cookies = ParseCookieString(cachedCookie);

        try
        {
            using var client = CreateHttpClient(userAgent, cookies);
            using var response = await client.GetAsync(url, ct);
            _logger.LogInformation("Direct request status: {StatusCode}", response.StatusCode);
            var content = await response.Content.ReadAsStringAsync(ct);

            if (content.Contains("IP is banned") || content.Contains("Access denied"))
            {
                _logger.LogWarning("Direct request hit a ban/access-denied page, clearing cached JavLibrary session");
                _redisCache.ClearCache("javlibrary", requestRefresh: true, reason: "access-denied");
                throw new InvalidOperationException("JavLibrary 直连命中封禁/拒绝访问页面");
            }
            if (response.StatusCode == HttpStatusCode.Forbidden ||
                response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                !response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Direct request blocked ({Status}), clearing cached JavLibrary session", response.StatusCode);
                _redisCache.ClearCache("javlibrary", requestRefresh: true, reason: $"http-{(int)response.StatusCode}");
                throw new InvalidOperationException($"JavLibrary 直连被拦截（HTTP {(int)response.StatusCode}）");
            }
            if (BuiltinBrowserFetcher.IsLikelyChallenge(content) ||
                content.Contains("Checking your browser") ||
                string.IsNullOrWhiteSpace(content))
            {
                _logger.LogWarning("Cloudflare challenge detected on direct request, clearing cached JavLibrary session");
                _redisCache.ClearCache("javlibrary", requestRefresh: true, reason: "cloudflare-challenge");
                throw new InvalidOperationException("JavLibrary 直连返回 Cloudflare 挑战/空页面");
            }

            var ua = userAgent ?? cachedUserAgent;
            return (content, cookies, ua);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Direct request failed, clearing cache");
            _redisCache.ClearCache();
            throw new InvalidOperationException("JavLibrary 直连失败：" + ex.Message, ex);
        }
    }

    private async Task<(string html, Dictionary<string, string>? cookies, string? userAgent)> FetchWithFlareSolverr(string url, int maxRetries = 3, CancellationToken ct = default)
    {
        var result = await _flareSolverr.RequestAsync(url, maxRetries, ct);

        if (result.Cookies != null)
            _redisCache.SaveCookie(CookieToString(result.Cookies));

        var newUserAgent = result.UserAgent;
        if (!string.IsNullOrEmpty(newUserAgent))
        {
            _redisCache.SaveUserAgent(newUserAgent);
            _logger.LogInformation("Updated cookies and user-agent from FlareSolverr to Redis");
        }
        return (result.Html, result.Cookies, newUserAgent);
    }

    private Dictionary<string, string>? ParseCookieString(string cookieString)
    {
        if (string.IsNullOrEmpty(cookieString)) return null;

        var cookies = new Dictionary<string, string>();
        var parts = cookieString.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var kv = part.Trim().Split('=', 2);
            if (kv.Length == 2)
            {
                cookies[kv[0]] = kv[1];
            }
        }
        return cookies.Count > 0 ? cookies : null;
    }

    private string CookieToString(Dictionary<string, string> cookies)
    {
        return string.Join("; ", cookies.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private void SaveToCache(string? userAgent, Dictionary<string, string>? cookies)
    {
        try
        {
            if (!string.IsNullOrEmpty(userAgent))
            {
                _redisCache.SaveUserAgent(userAgent);
            }

            if (cookies != null && cookies.Count > 0)
            {
                _redisCache.SaveCookie(CookieToString(cookies));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save to cache");
        }
    }

    /// <summary>自建内置无头浏览器抓取（保留供调试/兼容使用）。</summary>
    private Task<(string html, Dictionary<string, string>? cookies, string? userAgent)> FetchFallbackAsync(string url, CancellationToken ct = default)
        => FetchWithBuiltin(url, ct: ct);

    private async Task<(string html, Dictionary<string, string>? cookies, string? userAgent)> FetchWithBuiltin(string url, CancellationToken ct = default)
    {
        _logger.LogInformation("Using builtin headless browser fetcher for {Url}...", url);
        var result = await _builtin.FetchAsync(url, ct);
        var ua = string.IsNullOrWhiteSpace(result.UserAgent) ? null : result.UserAgent;
        if (!string.IsNullOrEmpty(ua))
            _logger.LogInformation("Updated cookies and user-agent from builtin browser to Redis");
        if (ua != null || (result.Cookies != null && result.Cookies.Count > 0))
            SaveToCache(ua, result.Cookies);
        if (result.ChallengeStillPresent)
        {
            _logger.LogWarning("Builtin browser still sees a challenge page for {Url} (html length {Length})", url, result.Html.Length);
            throw new InvalidOperationException($"JavLibrary 返回 Cloudflare 挑战页，无法通过（{url}）");
        }
        return (result.Html, result.Cookies, ua);
    }

    /// <summary>
    /// 按页码获取更新列表
    /// </summary>
    public async Task<VideoPageResult> GetUpdatesByPage(int page = 1, CancellationToken ct = default, int taskId = 0)
    {
        string url = $"{SiteUrl}/vl_update.php?page={page}";
        var (html, _, _) = await FetchUrl(url, ct);

        _logger.LogInformation("Fetched HTML length: {Length}, first 500 chars: {Preview}",
            html.Length, html.Substring(0, Math.Min(500, html.Length)));

        // First parse the list to get video URLs
        var listResult = ParseVideoList(html, page);

        _logger.LogInformation("Parsed {Count} videos from list, URLs: {Urls}", listResult.Videos.Count,
            string.Join(", ", listResult.Videos.Take(3).Select(v => v.Url)));

        // Then fetch each video's detail page for full info using URL from list page
        var videos = new List<Video>();
        _logger.LogInformation("Processing {Count} videos from list page", listResult.Videos.Count);

        if (listResult.Videos.Count == 0)
        {
            return new VideoPageResult
            {
                Videos = new List<Video>(),
                CurrentPage = page,
                TotalPages = listResult.TotalPages,
                TotalCount = listResult.TotalCount
            };
        }

        foreach (var video in listResult.Videos)
        {
            try
            {
                Video? detail = null;
                try
                {
                    // Use the URL from the list page to get the actual detail page
                    if (!string.IsNullOrEmpty(video.Url))
                    {
                        // 详情页抓取也写任务日志：页面抓取的静默期最长，逐条报进度便于判断是否卡住
                        if (taskId > 0) CrawlTaskLog.Add(taskId, $"{video.Code}: 开始抓取详情");
                        _logger.LogInformation("Fetching detail for: {Code}, URL: {Url}", video.Code, video.Url);
                        detail = await GetVideoByUrl(video.Url, ct);
                        _logger.LogInformation("Got detail for: {Code}", video.Code);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to fetch detail for {Code}", video.Code);
                }

                if (detail != null)
                {
                    videos.Add(detail);
                    _logger.LogInformation("Added video: {Code}", detail.Code);
                }
                else
                {
                    // If detail fetch fails, keep the basic info from list and try to save
                    if (!string.IsNullOrEmpty(video.Code))
                    {
                        await _databaseService.UpsertVideo(video);
                    }
                    videos.Add(video);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to process video {Code}, using list info", video.Code);
                videos.Add(video);
            }
        }

        _logger.LogInformation("Returning {Count} videos", videos.Count);

        return new VideoPageResult
        {
            Videos = videos,
            CurrentPage = page,
            TotalPages = listResult.TotalPages,
            TotalCount = listResult.TotalCount
        };
    }

    /// <summary>
    /// 按番号搜索 - 获取详情页信息
    /// 两种情况：
    /// 1. 搜索到1个影片 -> 直接是详情页
    /// 2. 搜索到多个影片 -> 列表页，需要逐个获取详情页
    /// </summary>
    public async Task<List<Video>> SearchByCode(string code)
    {
        return await SearchByCode(code, CancellationToken.None);
    }

    public async Task<List<Video>> SearchByCode(string code, CancellationToken ct)
    {
        var videos = new List<Video>();

        // First get the search results page
        string searchUrl = $"{SiteUrl}/vl_searchbyid.php?keyword={Uri.EscapeDataString(code)}";
        var (html, _, _) = await FetchUrl(searchUrl, ct);

        // Check if this is a detail page (single result) or list page
        var listResult = ParseVideoList(html, 1);

        // Case 1: Single result - directly a detail page
        if (listResult.Videos.Count == 1 && !string.IsNullOrEmpty(listResult.Videos[0].Url))
        {
            var firstVideo = listResult.Videos[0];
            // Check if it's already a detail page by checking for detail-specific elements
            var isDetailPage = html.Contains("video_title") || html.Contains("sample-box") ||
                               html.Contains("star-name") || html.Contains("genre");

            if (isDetailPage)
            {
                // Already a detail page, parse directly
                var detailVideo = ParseVideoDetail(html, firstVideo.Url);
                if (detailVideo != null)
                {
                    if (string.IsNullOrEmpty(detailVideo.Code))
                    {
                        detailVideo.Code = firstVideo.Code;
                    }
                    videos.Add(detailVideo);
                    await _databaseService.UpsertVideo(detailVideo);
                    _logger.LogInformation("Single result - parsed as detail page for {Code}", code);
                }
            }
            else
            {
                // It's a list page with 1 item, fetch the detail page
                try
                {
                    var (detailHtml, _, _) = await FetchUrl(firstVideo.Url, ct);
                    var detailVideo = ParseVideoDetail(detailHtml, firstVideo.Url);
                    if (detailVideo != null)
                    {
                        if (string.IsNullOrEmpty(detailVideo.Code))
                        {
                            detailVideo.Code = firstVideo.Code;
                        }
                        videos.Add(detailVideo);
                        await _databaseService.UpsertVideo(detailVideo);
                        _logger.LogInformation("Single result - fetched detail page for {Code}", code);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to get detail for {Url}", firstVideo.Url);
                }
            }
        }
        // Case 2: Multiple results - list page, need to fetch each detail page
        else if (listResult.Videos.Count > 1)
        {
            _logger.LogInformation("Search found {Count} videos for {Code}, fetching detail pages...", listResult.Videos.Count, code);

            foreach (var video in listResult.Videos)
            {
                try
                {
                    if (string.IsNullOrEmpty(video.Url)) continue;

                    var (detailHtml, _, _) = await FetchUrl(video.Url, ct);
                    var detailVideo = ParseVideoDetail(detailHtml, video.Url);

                    if (detailVideo != null)
                    {
                        // Preserve the code from search result if detail doesn't have it
                        if (string.IsNullOrEmpty(detailVideo.Code))
                        {
                            detailVideo.Code = video.Code;
                        }
                        videos.Add(detailVideo);

                        // Save to database
                        await _databaseService.UpsertVideo(detailVideo);

                        await Task.Delay(300, ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to get detail for {Url}", video.Url);
                }
            }
        }
        else
        {
            // No results from list parsing, try to parse as detail page directly
            _logger.LogInformation("No list results, trying to parse as detail page for {Code}", code);
            var detailVideo = ParseVideoDetail(html, searchUrl);
            if (detailVideo != null)
            {
                detailVideo.Code = code;
                videos.Add(detailVideo);
                await _databaseService.UpsertVideo(detailVideo);
            }
        }

        return videos;
    }

    /// <summary>
    /// Fetch video detail by direct URL from list page
    /// </summary>
    public async Task<Video?> GetVideoByUrl(string url, CancellationToken ct = default)
    {
        _logger.LogInformation("GetVideoByUrl: fetching {Url}", url);
        var (html, _, _) = await FetchUrl(url, ct);
        _logger.LogInformation("GetVideoByUrl: got HTML length {Length}, first 500 chars: {Preview}", html.Length, html.Substring(0, Math.Min(500, html.Length)));

        var video = ParseVideoDetail(html, url);
        _logger.LogInformation("GetVideoByUrl: parsed video, Code: {Code}, Title: {Title}", video?.Code, video?.Title);

        if (video != null)
        {
            await _databaseService.UpsertVideo(video);
        }

        return video;
    }

    /// <summary>
    /// URL 任务入口：抓取一次 HTML，按页面结构自动区分详情页和列表页。
    /// 详情页直接解析并入库；列表页只返回本页基础条目和页面自身的下一页地址。
    /// </summary>
    public async Task<CrawlUrlPageResult> GetUrlPageAsync(string url, CancellationToken ct = default, int taskId = 0)
    {
        url = CrawlUrlHelper.NormalizeAbsoluteUrl(url);
        if (url.Length == 0) return new CrawlUrlPageResult();

        var (html, _, _) = await FetchUrl(url, ct);
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        if (CrawlUrlHelper.IsJavLibraryDetailDocument(doc))
        {
            var video = ParseVideoDetail(html, url);
            if (video != null) await _databaseService.UpsertVideo(video);
            return new CrawlUrlPageResult
            {
                Kind = video == null ? "unknown" : "detail",
                Video = video,
                CurrentPage = 1
            };
        }

        var page = CrawlUrlHelper.GetPageNumber(url, SourceKey);
        var list = ParseVideoList(html, page);
        var next = CrawlUrlHelper.GetJavLibraryNextPageUrl(doc, url);
        _logger.LogInformation("JavLibrary URL page {Url}: list page {Page}, {Count} items, totalPages={Total}, hasNext={HasNext}",
            url, page, list.Videos.Count, list.TotalPages, next.Length > 0);
        return new CrawlUrlPageResult
        {
            Kind = list.Videos.Count > 0 || next.Length > 0 ? "list" : "unknown",
            Videos = list.Videos,
            CurrentPage = page,
            TotalPages = list.TotalPages,
            NextPageUrl = next
        };
    }

    /// <summary>
    /// 获取最新更新的第一页
    /// </summary>
    public async Task<VideoPageResult> GetLatestUpdates()
    {
        return await GetUpdatesByPage(1);
    }

    private VideoPageResult ParseVideoList(string html, int page)
    {
        var result = new VideoPageResult
        {
            CurrentPage = page
        };

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        _logger.LogInformation("Parsing list page, HTML length: {Length}", html.Length);

        // Check if page is empty or has error
        if (string.IsNullOrWhiteSpace(html))
        {
            _logger.LogWarning("HTML is empty");
            return result;
        }

        // Find pagination info - actual class is "page_selector"
        var pagination = doc.DocumentNode.SelectSingleNode("//div[@class='page_selector']");
        if (pagination != null)
        {
            var pageLinks = pagination.SelectNodes(".//a[@class='page']");
            if (pageLinks != null)
            {
                int maxPage = page;
                foreach (var link in pageLinks)
                {
                    var pageNum = link.InnerText.Trim();
                    if (int.TryParse(pageNum, out int num) && num > maxPage)
                    {
                        maxPage = num;
                    }
                }
                result.TotalPages = maxPage;
                _logger.LogInformation("Found pagination, max page: {MaxPage}", maxPage);
            }
        }

        // Find video items - based on actual HTML structure
        var items = doc.DocumentNode.SelectNodes("//div[@class='video']");

        _logger.LogInformation("Found {Count} video items", items?.Count ?? 0);

        if (items != null)
        {
            foreach (var item in items)
            {
                var video = ParseVideoItem(item);
                if (video != null)
                {
                    result.Videos.Add(video);
                }
            }
        }

        result.TotalCount = result.Videos.Count * Math.Max(1, result.TotalPages);

        return result;
    }

    private Video? ParseVideoItem(HtmlNode item)
    {
        try
        {
            var video = new Video { Site = SiteId };

            // Get ID from <div class="id">
            var idElem = item.SelectSingleNode(".//div[@class='id']");
            if (idElem != null)
            {
                video.Code = idElem.InnerText.Trim();
            }

            // Get title from <div class="title">
            var titleElem = item.SelectSingleNode(".//div[@class='title']");
            if (titleElem != null)
            {
                video.Title = titleElem.InnerText.Trim();
            }

            // Get link and URL
            var link = item.SelectSingleNode(".//a[@href]");
            if (link != null)
            {
                string href = link.GetAttributeValue("href", "");
                if (!string.IsNullOrEmpty(href) && !href.StartsWith("http"))
                {
                    // Convert relative path like ./javlicicqe.html to full URL
                    href = href.TrimStart('.', '/');
                    video.Url = $"{SiteUrl}/{href}";
                }
                else
                {
                    video.Url = href;
                }
            }

            // Get cover image
            var img = item.SelectSingleNode(".//img");
            if (img != null)
            {
                string src = img.GetAttributeValue("src", "");
                if (!string.IsNullOrEmpty(src))
                {
                    video.CoverImage = src;
                }
            }

            var dateElem = item.SelectSingleNode(".//date");
            if (dateElem != null)
            {
                var dateStr = dateElem.InnerText.Trim();
                if (DateTime.TryParse(dateStr, out var date))
                {
                    video.ReleaseDate = DateOnly.FromDateTime(date);
                }
            }

            // Return video even without code - it might have title
            return video;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse video item");
            return null;
        }
    }

    private Video? ParseVideoDetail(string html, string url)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var noResult = doc.DocumentNode.SelectSingleNode("//div[@class='no-result']");
        if (noResult != null)
        {
            return null;
        }

        var video = new Video
        {
            Url = url,
            Site = SiteId
        };

        var videoId = doc.DocumentNode.SelectSingleNode("//div[@id='video_id']//td[@class='text']");
        if (videoId != null)
        {
            video.Code = videoId.InnerText.Trim();
            _logger.LogInformation("Parsed code from detail: {Code}", video.Code);
        }
        if (string.IsNullOrEmpty(video.Code))
        {
            var codeMatch = Regex.Match(url, @"[a-zA-Z]+-\d+", RegexOptions.IgnoreCase);
            if (codeMatch.Success)
            {
                video.Code = codeMatch.Value.ToUpper();
            }
        }

        var title = doc.DocumentNode.SelectSingleNode("//h3[@class='post-title']") ??
                    doc.DocumentNode.SelectSingleNode("//div[@class='video-title']") ??
                    doc.DocumentNode.SelectSingleNode("//div[@id='video_title']") ??
                    doc.DocumentNode.SelectSingleNode("//h2[@class='title']");
        if (title != null)
        {
            video.Title = title.InnerText.Trim().Replace("\n订正", "").Replace(" 订正", "").Trim();
        }

        var cover = doc.DocumentNode.SelectSingleNode("//div[@id='video_jacket']//img") ??
                    doc.DocumentNode.SelectSingleNode("//div[@class='jacket']//img");
        if (cover != null)
        {
            video.CoverImage = cover.GetAttributeValue("src", "");
            if (!string.IsNullOrEmpty(video.CoverImage) && !video.CoverImage.StartsWith("http"))
            {
                video.CoverImage = SiteUrl + "/" + video.CoverImage.TrimStart('/');
            }
        }

        var releaseDate = doc.DocumentNode.SelectSingleNode("//div[@id='video_date']//span[@class='date']") ??
                          doc.DocumentNode.SelectSingleNode("//span[@class='date']") ??
                          doc.DocumentNode.SelectSingleNode("//td[text()='发行日期:']/following-sibling::td") ??
                          doc.DocumentNode.SelectSingleNode("//td[contains(text(),'发行')]/following-sibling::td");
        if (releaseDate != null)
        {
            var dateStr = releaseDate.InnerText.Trim();
            string[] formats = { "yyyy-MM-dd", "yyyy/MM/dd", "yyyy.MM.dd", "dd-MM-yyyy", "dd/MM/yyyy", "MM/dd/yyyy" };
            foreach (var format in formats)
            {
                if (DateTime.TryParseExact(dateStr, format, null, System.Globalization.DateTimeStyles.None, out var date))
                {
                    video.ReleaseDate = DateOnly.FromDateTime(date);
                    break;
                }
            }
            if (video.ReleaseDate == null && DateTime.TryParse(dateStr, out var parsedDate))
            {
                video.ReleaseDate = DateOnly.FromDateTime(parsedDate);
            }
        }

        var director = doc.DocumentNode.SelectSingleNode("//div[@id='video_director']//span[@class='director']//a") ??
                       doc.DocumentNode.SelectSingleNode("//div[@class='director']//a");
        if (director != null)
        {
            video.Director = director.InnerText.Trim();
        }

        var publisher = doc.DocumentNode.SelectSingleNode("//div[@id='video_maker']//span[@class='maker']//a") ??
                        doc.DocumentNode.SelectSingleNode("//div[@class='maker']//a");
        if (publisher != null)
        {
            video.Publisher = publisher.InnerText.Trim();
        }

        var genreLinks = doc.DocumentNode.SelectNodes("//div[@id='video_genres']//a") ??
                         doc.DocumentNode.SelectNodes("//div[@class='genre']//a");
        if (genreLinks != null)
        {
            video.Genres = genreLinks.Select(g => g.InnerText.Trim()).ToList();
        }

        var actorLinks = doc.DocumentNode.SelectNodes("//div[@id='video_cast']//a") ??
                         doc.DocumentNode.SelectNodes("//span[@class='cast']//a");
        if (actorLinks != null)
        {
            video.Actors = actorLinks.Select(a => a.InnerText.Trim()).ToList();
        }

        var sampleImages = doc.DocumentNode.SelectNodes("//div[@class='sample-image']//img");
        if (sampleImages != null)
        {
            video.SampleImages = sampleImages
                .Select(img => img.GetAttributeValue("src", ""))
                .Where(src => !string.IsNullOrEmpty(src))
                .Select(src => src.StartsWith("http") ? src : SiteUrl + "/" + src.TrimStart('/'))
                .ToList();
        }

        return video;
    }

    /// <summary>
    /// 获取原始HTML用于调试
    /// </summary>
    public async Task<string> GetRawHtml(string url)
    {
        var (html, _, _) = await FetchUrl(url);
        return html;
    }

    /// <summary>
    /// 直接获取HTML（用于调试）
    /// </summary>
    public async Task<(string html, Dictionary<string, string>? cookies, string? userAgent)> FetchUrlDebug(string url)
    {
        return await FetchUrl(url);
    }
}
