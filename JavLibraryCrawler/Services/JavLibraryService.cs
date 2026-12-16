using System.Net;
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
    private readonly ScraplingFetcherClient _scrapling;

    public JavLibraryService(RedisCacheService redisCache, DatabaseService databaseService, IHttpClientFactory httpClientFactory, ILogger<JavLibraryService> logger)
    {
        _redisCache = redisCache;
        _databaseService = databaseService;
        _logger = logger;
        _flareSolverr = new FlareSolverrClient(httpClientFactory, logger);
        _scrapling = new ScraplingFetcherClient(httpClientFactory, logger);
    }

    private string GetDefaultUserAgent()
    {
        return "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
    }

    private HttpClient CreateHttpClient(string? userAgent, Dictionary<string, string>? cookies)
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer()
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
            Timeout = TimeSpan.FromSeconds(30)
        };

        client.DefaultRequestHeaders.Add("User-Agent", userAgent ?? GetDefaultUserAgent());
        client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,*/*;q=0.8");
        client.DefaultRequestHeaders.Add("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");

        return client;
    }

    private async Task<(string html, Dictionary<string, string>? cookies, string? userAgent)> FetchUrl(string url, CancellationToken ct = default)
    {
        _logger.LogInformation("Fetching: {Url}", url);

        // Scrapling 模式：直接走常驻浏览器会话（自带 cookie/UA，跳过 Redis 直连与回写）
        if (CrawlerSetting.FetchMode == CrawlerFetchMode.Scrapling)
        {
            return await FetchWithScrapling(url, ct: ct);
        }

        // Try to get cookie and user-agent from Redis
        var cachedUserAgent = _redisCache.GetUserAgent();
        var cachedCookie = _redisCache.GetCookie();

        Dictionary<string, string>? cookies = null;
        string? userAgent = cachedUserAgent;

        if (!string.IsNullOrEmpty(cachedCookie))
        {
            cookies = ParseCookieString(cachedCookie);
        }

        // Try direct request with cached credentials
        try
        {
            using var client = CreateHttpClient(userAgent, cookies);
            var response = await client.GetAsync(url, ct);

            _logger.LogInformation("Direct request status: {StatusCode}", response.StatusCode);

            string content = await response.Content.ReadAsStringAsync();

            // Check for IP ban
            if (content.Contains("IP is banned") || content.Contains("Access denied") || content.Contains("Cloudflare"))
            {
                _logger.LogWarning("IP may be banned, retrying...");
                await Task.Delay(5000, ct);
                return await FetchUrl(url, ct);
            }

            if (response.StatusCode == HttpStatusCode.Forbidden ||
                response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                !response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Direct request blocked, clearing cache and using FlareSolverr...");
                _redisCache.ClearCache();
                return await FetchWithFlareSolverr(url, ct: ct);
            }

            if (content.Contains("Checking your browser") ||
                content.Contains("ray ID") || string.IsNullOrWhiteSpace(content))
            {
                _logger.LogWarning("Cloudflare block detected, clearing cache and using FlareSolverr...");
                _redisCache.ClearCache();
                return await FetchWithFlareSolverr(url, ct: ct);
            }

            // Success - save cookie and user-agent to Redis
            var ua = userAgent ?? cachedUserAgent;
            SaveToCache(ua, cookies);
            return (content, cookies, ua);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 用户停止：取消必须透传，不能被下面的宽 catch 吞掉去走 FlareSolverr
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Direct request failed, clearing cache and using FlareSolverr...");
            _redisCache.ClearCache();
            return await FetchWithFlareSolverr(url, ct: ct);
        }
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

    private async Task<(string html, Dictionary<string, string>? cookies, string? userAgent)> FetchWithFlareSolverr(string url, int maxRetries = 3, CancellationToken ct = default)
    {
        var result = await _flareSolverr.RequestAsync(url, maxRetries, ct);

        // 保存 cookies 到 Redis（无 domain；仅当响应含 cookies 数组时，空数组也存——与原逻辑一致）
        if (result.Cookies != null)
        {
            _redisCache.SaveCookie(CookieToString(result.Cookies));
        }

        // 保存 user-agent（非空才存）；返回值透传原始值（null/""/非空，与原逻辑一致）
        var newUserAgent = result.UserAgent;
        if (!string.IsNullOrEmpty(newUserAgent))
        {
            _redisCache.SaveUserAgent(newUserAgent);
            _logger.LogInformation("Updated cookies and user-agent from FlareSolverr to Redis");
        }

        return (result.Html, result.Cookies, newUserAgent);
    }

    private async Task<(string html, Dictionary<string, string>? cookies, string? userAgent)> FetchWithScrapling(string url, int maxRetries = 3, CancellationToken ct = default)
    {
        var html = await _scrapling.FetchAsync(url, maxRetries, ct);
        // Scrapling 浏览器会话自带 cookie/UA，无需 Redis 直连/回写
        return (html, null, null);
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
        var videos = new List<Video>();

        // First get the search results page
        string searchUrl = $"{SiteUrl}/vl_searchbyid.php?keyword={Uri.EscapeDataString(code)}";
        var (html, _, _) = await FetchUrl(searchUrl);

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
                    var (detailHtml, _, _) = await FetchUrl(firstVideo.Url);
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

                    var (detailHtml, _, _) = await FetchUrl(video.Url);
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

                        await Task.Delay(300);
                    }
                }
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