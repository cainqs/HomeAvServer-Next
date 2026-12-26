using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using JavLibraryCrawler.Models;

namespace JavLibraryCrawler.Services;

public class JavBusService : ISourceFetcher
{
    private const string SiteUrl = "https://www.javbus.com";
    private const string SiteUrlCn = "https://www.javbus.com/zh";

    // ISourceFetcher 元数据
    public string SourceKey => "javbus";
    public int SiteId => 1;
    public string BaseUrl => SiteUrl;
    private readonly RedisCacheService _redisCache;
    private readonly DatabaseService _databaseService;
    private readonly ILogger<JavBusService> _logger;
    private readonly FlareSolverrClient _flareSolverr;
    private readonly BuiltinBrowserFetcher _builtin;

    public class MagnetResult
    {
        public string MagnetUrl { get; set; } = "";
        public string? FileSize { get; set; }
    }

    public JavBusService(
        RedisCacheService redisCache,
        DatabaseService databaseService,
        IHttpClientFactory httpClientFactory,
        ILogger<JavBusService> logger)
    {
        _redisCache = redisCache;
        _databaseService = databaseService;
        _logger = logger;
        _flareSolverr = new FlareSolverrClient(httpClientFactory, logger);
        _builtin = BuiltinBrowserFetcher.GetShared(logger);
    }

    private string GetDefaultUserAgent()
    {
        // 使用较新的桌面 Chrome UA：旧 UA / 缺少客户端提示头会被 JavBus 判为自动化并跳转 driver-verify 答题页
        return "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36";
    }

    private HttpClient CreateHttpClient(string? userAgent, Dictionary<string, string>? cookies)
    {
        var handler = new SocketsHttpHandler
        {
            CookieContainer = new CookieContainer(),
            // javbus 的年龄验证门：POST 提交「確認」后返回 302，但响应体里就是真实内容，
            // 因此禁用自动跳转，直接读取 302 响应体。
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        // JavBus 的 IPv6 在此网络不可达；强制 IPv4，避免直连无谓超时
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
            Timeout = TimeSpan.FromSeconds(15)
        };

        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent ?? GetDefaultUserAgent());
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
        client.DefaultRequestHeaders.TryAddWithoutValidation("sec-ch-ua", "\"Google Chrome\";v=\"159\", \"Chromium\";v=\"159\", \"Not_A Brand\";v=\"24\"");
        client.DefaultRequestHeaders.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
        client.DefaultRequestHeaders.TryAddWithoutValidation("sec-ch-ua-platform", "\"macOS\"");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Site", "none");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-User", "?1");

        return client;
    }

    private async Task<string> FetchUrl(string url, CancellationToken ct = default)
    {
        _logger.LogInformation("Fetching JavBus: {Url}", url);

        var steps = CrawlerSetting.JavBusSteps ?? Array.Empty<SourceFetchStep>();
        for (var i = 0; i < steps.Length && i < 3; i++)
        {
            var step = steps[i];
            if (step == SourceFetchStep.Fail)
                throw new InvalidOperationException($"JavBus 抓取策略优先级 {i + 1} 为「失败」，停止抓取（{url}）");

            try
            {
                if (step == SourceFetchStep.Direct)
                {
                    _logger.LogInformation("JavBus 优先级 {Step}/3：直连 {Url}", i + 1, url);
                    return await FetchDirectAsync(url, ct);
                }
                if (step == SourceFetchStep.FlareSolverr)
                {
                    _logger.LogInformation("JavBus 优先级 {Step}/3：FlareSolverr {Url}", i + 1, url);
                    return await FetchWithFlareSolverr(url, ct: ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "JavBus 优先级 {Step}/3 失败，继续下一优先级", i + 1);
            }
        }

        throw new InvalidOperationException("JavBus 所有抓取优先级均失败");
    }

    private async Task<string> FetchDirectAsync(string url, CancellationToken ct)
    {
        // javbus 对列表页和详情页加了「年龄验证」门：直接 POST 提交「確認」后读 302 响应体
        try
        {
            using var client = CreateHttpClient(GetDefaultUserAgent(), null);
            var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("Submit", "確認")
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
            request.Headers.TryAddWithoutValidation("Origin", "https://www.javbus.com");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.javbus.com/");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-User", "?1");
            using var response = await client.SendAsync(request, ct);

            _logger.LogInformation("Direct POST status: {StatusCode}", response.StatusCode);
            var content = await response.Content.ReadAsStringAsync(ct);
            var location = response.Headers.Location?.ToString() ?? "";

            if (response.StatusCode is System.Net.HttpStatusCode.Found or System.Net.HttpStatusCode.MovedPermanently
                && location.Contains("driver-verify", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("JavBus direct redirected to driver-verify ({Location}), clearing cache", location);
                _redisCache.ClearCache("javbus.com");
                throw new InvalidOperationException("JavBus 直连被重定向到年龄/人机验证页（driver-verify）");
            }

            if (IsVerificationPage(content) || BuiltinBrowserFetcher.IsLikelyChallenge(content))
            {
                _logger.LogWarning("Age/driver-verify gate still present after POST, clearing cache");
                _redisCache.ClearCache("javbus.com");
                throw new InvalidOperationException("JavBus 直连仍返回年龄/人机验证页（driver-verify）");
            }
            return content;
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
            _logger.LogWarning(ex, "Direct POST failed, clearing cache");
            _redisCache.ClearCache("javbus.com");
            throw new InvalidOperationException("JavBus 直连失败：" + ex.Message, ex);
        }
    }

    private async Task<string> FetchWithFlareSolverr(string url, int maxRetries = 3, CancellationToken ct = default)
    {
        var result = await _flareSolverr.RequestAsync(url, maxRetries, ct);
        var newUserAgent = result.UserAgent ?? GetDefaultUserAgent();
        _redisCache.SaveUserAgent("javbus.com", newUserAgent);
        if (result.Cookies != null && result.Cookies.Count > 0)
        {
            result.Cookies["existmag"] = "mag";
            _redisCache.SaveCookie("javbus.com", CookieToString(result.Cookies));
        }
        if (IsVerificationPage(result.Html))
        {
            _logger.LogWarning("JavBus FlareSolverr returned age/driver-verify page ({Url})", url);
            throw new InvalidOperationException("JavBus 通过 FlareSolverr 返回年龄/人机验证页（driver-verify），无法解析视频列表");
        }
        return result.Html;
    }

    /// <summary>回退抓取：始终使用自建内置无头浏览器。</summary>
    private Task<string> FetchByMode(string url, int maxRetries = 3, CancellationToken ct = default)
        => FetchWithBuiltin(url, ct);

    private async Task<string> FetchWithBuiltin(string url, CancellationToken ct = default)
    {
        _logger.LogInformation("Using builtin headless browser fetcher for JavBus {Url}...", url);
        var result = await _builtin.FetchAsync(url, ct);
        if (!string.IsNullOrWhiteSpace(result.UserAgent))
            _redisCache.SaveUserAgent("javbus.com", result.UserAgent);
        if (result.Cookies != null && result.Cookies.Count > 0)
        {
            result.Cookies["existmag"] = "mag";
            _redisCache.SaveCookie("javbus.com", CookieToString(result.Cookies));
        }
        if (result.ChallengeStillPresent)
        {
            _logger.LogWarning("Builtin browser still sees a challenge page for JavBus {Url} (html length {Length})", url, result.Html.Length);
            throw new InvalidOperationException($"JavBus 返回挑战页，无法通过（{url}）");
        }
        return result.Html;
    }

    /// <summary>JavBus 年龄/人机验证页识别（driver-verify 答题页 / ageVerify 弹窗）。</summary>
    private static bool IsVerificationPage(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return true;
        return html.Contains("driver-verify", StringComparison.OrdinalIgnoreCase)
            || html.Contains("ageVerify", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Age Verification", StringComparison.OrdinalIgnoreCase)
            || html.Contains("userAnswers[", StringComparison.OrdinalIgnoreCase);
    }

    private Dictionary<string, string>? ParseCookieString(string cookieString)
    {
        var dict = new Dictionary<string, string>();
        var pairs = cookieString.Split(';');
        foreach (var pair in pairs)
        {
            var parts = pair.Split('=');
            if (parts.Length == 2)
            {
                dict[parts[0].Trim()] = parts[1].Trim();
            }
        }
        return dict;
    }

    private void SaveToCache(string? userAgent, Dictionary<string, string>? cookies, string html)
    {
        if (!string.IsNullOrEmpty(userAgent))
        {
            _redisCache.SaveUserAgent("javbus.com", userAgent);
        }

        // Add existmag=mag to filter videos with magnet links
        if (cookies != null && cookies.Count > 0)
        {
            cookies["existmag"] = "mag";
            _redisCache.SaveCookie("javbus.com", CookieToString(cookies));
        }
    }

    private string CookieToString(Dictionary<string, string> cookies)
    {
        return string.Join(";", cookies.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    /// <summary>
    /// Get updates by page number (censored/有码区)
    /// </summary>
    public async Task<VideoPageResult> GetUpdatesByPage(int page = 1, CancellationToken ct = default, int taskId = 0)
    {
        // JavBus uses / for censored videos, /page/N for subsequent pages
        var url = page == 1 ? $"{SiteUrl}/" : $"{SiteUrl}/page/{page}";
        _logger.LogInformation("Fetching updates from: {Url}", url);
        var html = await FetchUrl(url, ct);
        var result = ParseVideoList(html, page);

        // Fetch detail page for each video to get correct cover image
        var updatedVideos = new List<Video>();
        foreach (var video in result.Videos)
        {
            try
            {
                if (!string.IsNullOrEmpty(video.Url))
                {
                    // 详情页抓取也写任务日志：逐条报进度便于判断是否卡住
                    if (taskId > 0) CrawlTaskLog.Add(taskId, $"{video.Code}: 开始抓取详情");
                    var detailHtml = await FetchUrl(video.Url, ct);
                    var detailVideo = ParseVideoDetail(detailHtml, video.Url);
                    if (detailVideo != null)
                    {
                        // Keep code from list page if detail doesn't have it
                        if (string.IsNullOrEmpty(detailVideo.Code))
                        {
                            detailVideo.Code = video.Code;
                        }
                        updatedVideos.Add(detailVideo);
                        await _databaseService.UpsertVideo(detailVideo);
                    }
                }
                else
                {
                    // No detail URL, save with list page data
                    updatedVideos.Add(video);
                    await _databaseService.UpsertVideo(video);
                }
                await Task.Delay(300, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch detail for video {Code}", video.Code);
                // Save with list page data
                updatedVideos.Add(video);
                await _databaseService.UpsertVideo(video);
            }
        }

        result.Videos = updatedVideos;

        return result;
    }

    /// <summary>
    /// Search video by code - JavBus uses direct URL like /VDD-100, returns detail info
    /// </summary>
    public async Task<List<Video>> SearchByCode(string code)
    {
        return await SearchByCode(code, CancellationToken.None);
    }

    public async Task<List<Video>> SearchByCode(string code, CancellationToken ct)
    {
        var videos = new List<Video>();
        var url = $"{SiteUrl}/{Uri.EscapeDataString(code.ToUpper())}";
        var html = await FetchUrl(url, ct);
        var video = ParseVideoDetail(html, url);
        if (video != null)
        {
            // Save to database (will merge with existing data)
            await _databaseService.UpsertVideo(video);
            videos.Add(video);
        }
        return videos;
    }

    /// <summary>
    /// Get video detail by URL
    /// </summary>
    public async Task<Video?> GetVideoByUrl(string url, CancellationToken ct = default)
    {
        var html = await FetchUrl(url, ct);
        var video = ParseVideoDetail(html, url);
        if (video != null)
        {
            await _databaseService.UpsertVideo(video);
        }
        return video;
    }

    /// <summary>
    /// URL 任务入口：抓取一次 HTML，按页面结构自动区分详情页和列表页。
    /// 详情页直接解析并入库；列表页返回本页基础条目以及站点分页的 next 链接。
    /// </summary>
    public async Task<CrawlUrlPageResult> GetUrlPageAsync(string url, CancellationToken ct = default, int taskId = 0)
    {
        url = CrawlUrlHelper.NormalizeAbsoluteUrl(url);
        if (url.Length == 0) return new CrawlUrlPageResult();

        var html = await FetchUrl(url, ct);
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        if (CrawlUrlHelper.IsJavBusDetailDocument(doc))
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
        var next = CrawlUrlHelper.GetJavBusNextPageUrl(doc, url);
        _logger.LogInformation("JavBus URL page {Url}: list page {Page}, {Count} items, hasNext={HasNext}",
            url, page, list.Videos.Count, next.Length > 0);
        return new CrawlUrlPageResult
        {
            Kind = list.Videos.Count > 0 || next.Length > 0 ? "list" : "unknown",
            Videos = list.Videos,
            CurrentPage = page,
            TotalPages = list.TotalPages,
            NextPageUrl = next
        };
    }

    private VideoPageResult ParseVideoList(string html, int page)
    {
        var result = new VideoPageResult
        {
            CurrentPage = page
        };

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        // Find video items - JavBus uses different class names, try multiple selectors
        var items = doc.DocumentNode.SelectNodes("//div[@class='movie-box']");
        if (items == null)
        {
            items = doc.DocumentNode.SelectNodes("//div[contains(@class, 'movie-box')]");
        }
        if (items == null)
        {
            items = doc.DocumentNode.SelectNodes("//a[contains(@class, 'movie-box')]");
        }
        if (items == null)
        {
            // Try to find any element that looks like a video item
            var allDivs = doc.DocumentNode.SelectNodes("//div[@class]");
            if (allDivs != null)
            {
                var movieDivs = allDivs.Where(d => d.GetAttributeValue("class", "").Contains("movie")).ToList();
                _logger.LogInformation("Found {Count} divs with 'movie' class", movieDivs.Count);
                foreach (var div in movieDivs.Take(3))
                {
                    _logger.LogInformation("Div class: {Class}", div.GetAttributeValue("class", ""));
                }
            }
        }

        _logger.LogInformation("Found {Count} video items on page {Page}", items?.Count ?? 0, page);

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

        result.TotalCount = result.Videos.Count;
        return result;
    }

    private Video? ParseVideoItem(HtmlNode item)
    {
        try
        {
            var video = new Video { Site = SiteId };

            // Get link - the movie-box is an <a> tag
            var link = item;
            if (link.Name != "a")
            {
                link = item.SelectSingleNode(".//a[@href]");
            }

            if (link == null) return null;

            // Get URL from href
            string href = link.GetAttributeValue("href", "");
            if (!string.IsNullOrEmpty(href))
            {
                video.Url = href;
            }

            // Extract code from URL like /032926_001
            var urlMatch = Regex.Match(href, @"/([A-Z0-9\-]+)$");
            if (urlMatch.Success)
            {
                video.Code = urlMatch.Groups[1].Value;
            }

            // Get title and date from the inner text
            var fullText = link.InnerText.Trim();
            // Try to find pattern "CODE / YYYY-MM-DD" at the end
            var codeDateMatch = Regex.Match(fullText, @"([A-Z0-9\-]+)\s*/\s*(\d{4}-\d{2}-\d{2})\s*$");
            if (codeDateMatch.Success)
            {
                video.Code = codeDateMatch.Groups[1].Value;
                var dateStr = codeDateMatch.Groups[2].Value;
                if (DateTime.TryParse(dateStr, out var date))
                {
                    video.ReleaseDate = DateOnly.FromDateTime(date);
                }
                // Get title (everything before the code/date)
                var titleText = fullText.Substring(0, codeDateMatch.Index).Trim();
                // Clean up whitespace
                video.Title = Regex.Replace(titleText, @"\s+", " ");
            }
            else
            {
                video.Title = fullText;
            }

            // Get cover image - from img tag
            var img = item.SelectSingleNode(".//img") ?? link.SelectSingleNode(".//img");
            if (img != null)
            {
                var src = img.GetAttributeValue("src", "") ?? img.GetAttributeValue("data-src", "");
                if (!string.IsNullOrEmpty(src) && src.StartsWith("http"))
                {
                    video.CoverImage = src;
                }
                else if (!string.IsNullOrEmpty(src))
                {
                    video.CoverImage = SiteUrl + src;
                }
            }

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

        // Check for no results
        var noResult = doc.DocumentNode.SelectSingleNode("//div[contains(@class, 'no-result')]");
        if (noResult != null)
        {
            return null;
        }

        var video = new Video
        {
            Url = url,
            Site = SiteId
        };

        // Get video code and title from title tag: "VDD-100 Wスチュワーデスin… - JavBus"
        var titleElem = doc.DocumentNode.SelectSingleNode("//title");
        if (titleElem != null)
        {
            var title = titleElem.InnerText.Trim();
            var match = Regex.Match(title, @"^([A-Z0-9\-]+)");
            if (match.Success)
            {
                video.Code = match.Groups[1].Value;
                // Title is after the code, before " - JavBus"
                var titleMatch = Regex.Match(title, @"^[A-Z0-9\-]+\s+(.+?)\s*-");
                if (titleMatch.Success)
                {
                    video.Title = titleMatch.Groups[1].Value.Trim();
                }
            }
        }

        // Get title from h3 tag (better for Chinese titles)
        var h3Elem = doc.DocumentNode.SelectSingleNode("//div[@class='container']//h3");
        if (h3Elem != null && string.IsNullOrEmpty(video.Title))
        {
            var h3Text = h3Elem.InnerText.Trim();
            // Remove code prefix if present
            var h3Match = Regex.Match(h3Text, @"^[A-Z0-9\-]+\s+(.+)$");
            video.Title = h3Match.Success ? h3Match.Groups[1].Value.Trim() : h3Text;
        }

        // Get cover image - from a[@class='bigImage']/img
        var coverLink = doc.DocumentNode.SelectSingleNode("//a[@class='bigImage']");
        if (coverLink != null)
        {
            var img = coverLink.SelectSingleNode(".//img");
            if (img != null)
            {
                var src = img.GetAttributeValue("src", "");
                if (!string.IsNullOrEmpty(src))
                {
                    video.CoverImage = src.StartsWith("http") ? src : SiteUrl + src;
                }
            }
        }

        // Get genres (類別)
        var genreLinks = doc.DocumentNode.SelectNodes("//span[@class='genre']//a[contains(@href, '/genre/')]");
        if (genreLinks != null)
        {
            video.Genres = genreLinks.Select(g => g.InnerText.Trim()).ToList();
        }

        // Get actors (演員) - from star-name div
        var actorLinks = doc.DocumentNode.SelectNodes("//div[contains(@class, 'star-name')]//a");
        if (actorLinks != null)
        {
            video.Actors = actorLinks.Select(a => a.InnerText.Trim()).ToList();
        }

        // Get release date (發行日期)
        var dateElem = doc.DocumentNode.SelectSingleNode("//span[contains(text(), '發行日期')]/following-sibling::text()");
        if (dateElem != null)
        {
            var dateStr = dateElem.InnerText?.Trim() ?? "";
            if (DateTime.TryParse(dateStr, out var date))
            {
                video.ReleaseDate = DateOnly.FromDateTime(date);
            }
        }

        // If not found, try alternative pattern
        if (video.ReleaseDate == null)
        {
            dateElem = doc.DocumentNode.SelectSingleNode("//span[contains(text(), '發行日期')]/following-sibling::span");
            if (dateElem != null)
            {
                var dateStr = dateElem.InnerText.Trim();
                if (DateTime.TryParse(dateStr, out var date))
                {
                    video.ReleaseDate = DateOnly.FromDateTime(date);
                }
            }
        }

        // Get director (導演)
        var directorElem = doc.DocumentNode.SelectSingleNode("//span[contains(text(), '導演')]/following-sibling::a");
        if (directorElem != null)
        {
            video.Director = directorElem.InnerText.Trim();
        }

        // Get publisher (發行商)
        var publisherElem = doc.DocumentNode.SelectSingleNode("//span[contains(text(), '發行商')]/following-sibling::a");
        if (publisherElem != null)
        {
            video.Publisher = publisherElem.InnerText.Trim();
        }

        // Get studio (製作商)
        var studioElem = doc.DocumentNode.SelectSingleNode("//span[contains(text(), '製作商')]/following-sibling::a");
        if (studioElem != null)
        {
            video.Studio = studioElem.InnerText.Trim();
        }

        // Get series (系列)
        var seriesElem = doc.DocumentNode.SelectSingleNode("//span[contains(text(), '系列')]/following-sibling::a");
        if (seriesElem != null)
        {
            video.Series = seriesElem.InnerText.Trim();
        }

        return video;
    }

    /// <summary>
    /// Get magnet links from video detail page
    /// </summary>
    public async Task<List<MagnetResult>> GetMagnets(string code)
    {
        var results = new List<MagnetResult>();

        try
        {
            var url = $"{SiteUrl}/{Uri.EscapeDataString(code.ToUpper())}";
            var html = await FetchUrl(url);

            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            // Find magnet links in the page
            var magnetLinks = doc.DocumentNode.SelectNodes("//a[contains(@href, 'magnet:')]");

            if (magnetLinks == null)
            {
                _logger.LogWarning("No magnet links found for {Code}", code);
                return results;
            }

            foreach (var link in magnetLinks)
            {
                var magnetUrl = WebUtility.HtmlDecode(link.GetAttributeValue("href", ""));
                if (string.IsNullOrEmpty(magnetUrl)) continue;

                // Try to find file size from parent element
                var parentTd = link.Ancestors("td").FirstOrDefault();
                var fileSize = "0KB";
                if (parentTd != null)
                {
                    var sizeElem = parentTd.SelectSingleNode(".//span[@class='text-warning']");
                    if (sizeElem != null)
                    {
                        fileSize = sizeElem.InnerText.Trim();
                    }
                }

                results.Add(new MagnetResult
                {
                    MagnetUrl = magnetUrl,
                    FileSize = string.IsNullOrEmpty(fileSize) ? "0KB" : fileSize
                });
            }

            _logger.LogInformation("Found {Count} magnets for {Code}", results.Count, code);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting magnets for {Code}", code);
        }

        return results;
    }
}
