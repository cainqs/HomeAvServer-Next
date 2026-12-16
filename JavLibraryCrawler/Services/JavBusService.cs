using System.Net;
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
    private readonly ScraplingFetcherClient _scrapling;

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
            CookieContainer = new CookieContainer(),
            // javbus 的年龄验证门：POST 提交「確認」后返回 302，但响应体里就是真实内容，
            // 因此禁用自动跳转，直接读取 302 响应体。
            AllowAutoRedirect = false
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
            Timeout = TimeSpan.FromSeconds(90)
        };

        client.DefaultRequestHeaders.Add("User-Agent", userAgent ?? GetDefaultUserAgent());
        client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,*/*;q=0.8");
        client.DefaultRequestHeaders.Add("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");

        return client;
    }

    private async Task<string> FetchUrl(string url, CancellationToken ct = default)
    {
        _logger.LogInformation("Fetching JavBus: {Url}", url);

        // javbus 现在对列表页和详情页都加了「年龄验证」门：直接 GET 只返回验证页（无内容）。
        // 但直接 POST 提交「確認」后，302 重定向的响应体里就是真实内容，
        // 因此统一改为 POST 提交年龄确认表单，并读取 302 响应体。
        try
        {
            using var client = CreateHttpClient(GetDefaultUserAgent(), null);
            var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("Submit", "確認")
            });
            var response = await client.PostAsync(url, form, ct);

            _logger.LogInformation("Direct POST status: {StatusCode}", response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();

            // 若仍然拿到年龄验证页或空内容，回退到抓取兜底（FlareSolverr / Scrapling 按模式）
            if (string.IsNullOrWhiteSpace(content) || content.Contains("Age Verification") || content.Contains("id=\"ageVerify\""))
            {
                _logger.LogWarning("Age gate still present after POST, using fallback fetcher...");
                _redisCache.ClearCache("javbus.com");
                return await FetchByMode(url, ct: ct);
            }

            return content;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 用户停止：取消必须透传，不能被下面的宽 catch 吞掉去走兜底抓取
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Direct POST failed, using fallback fetcher...");
            _redisCache.ClearCache("javbus.com");
            return await FetchByMode(url, ct: ct);
        }
    }

    /// <summary>
    /// 回退抓取按 FetchMode 路由：Scrapling 走常驻浏览器会话，否则走 FlareSolverr。
    /// </summary>
    private async Task<string> FetchByMode(string url, int maxRetries = 3, CancellationToken ct = default)
    {
        if (CrawlerSetting.FetchMode == CrawlerFetchMode.Scrapling)
        {
            return await _scrapling.FetchAsync(url, maxRetries, ct);
        }
        return await FetchWithFlareSolverr(url, maxRetries, ct);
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

    private async Task<string> FetchWithFlareSolverr(string url, int maxRetries = 3, CancellationToken ct = default)
    {
        var result = await _flareSolverr.RequestAsync(url, maxRetries, ct);

        // 保存 user-agent 与 cookies 到 Redis（javbus.com domain）；null 才用默认 UA（"" 透传，与原逻辑一致）
        string newUserAgent = result.UserAgent ?? GetDefaultUserAgent();
        _redisCache.SaveUserAgent("javbus.com", newUserAgent);
        if (result.Cookies != null && result.Cookies.Count > 0)
        {
            // Add existmag=mag to filter videos with magnet links
            result.Cookies["existmag"] = "mag";
            _redisCache.SaveCookie("javbus.com", CookieToString(result.Cookies));
        }

        return result.Html;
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
        var videos = new List<Video>();
        var url = $"{SiteUrl}/{Uri.EscapeDataString(code.ToUpper())}";
        var html = await FetchUrl(url);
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