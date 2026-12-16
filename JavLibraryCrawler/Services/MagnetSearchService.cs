using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using HtmlAgilityPack;

namespace JavLibraryCrawler.Services;

public class MagnetSearchService
{
    private const string NyaaBaseUrl = "https://sukebei.nyaa.si";

    // 直连 sukebei 用（磁力搜索不再依赖 FlareSolverr）：带浏览器 UA、Referer，避免裸 UA 被拒。
    // 强制 IPv4：sukebei 的 IPv6（2a03:2880:...）在此网络不可达，默认解析若先试 IPv6 会一直超时不切换
    // （实测 curl 走 IPv4 能拿到完整磁力表格）。故 ConnectCallback 只连接解析出的 IPv4 地址。
    private static readonly HttpClient _directHttp = new(CreateDirectHandler(Timeout.InfiniteTimeSpan))
    {
        Timeout = TimeSpan.FromSeconds(40)
    };

    /// <summary>构造只走 IPv4 的 SocketsHttpHandler（sukebei 的 IPv6 在本机网络不可达）。</summary>
    private static HttpMessageHandler CreateDirectHandler(TimeSpan connectTimeout)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = connectTimeout,
            AllowAutoRedirect = true
        };
        handler.ConnectCallback = async (ctx, ct) =>
        {
            var host = ctx.DnsEndPoint.Host;
            var port = ctx.DnsEndPoint.Port;
            var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);
            var ip = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.First();
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(ip, port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        };
        return handler;
    }

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<MagnetSearchService> _logger;
    private readonly ScraplingFetcherClient _scrapling;

    public MagnetSearchService(IHttpClientFactory httpClientFactory, ILogger<MagnetSearchService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _scrapling = new ScraplingFetcherClient(httpClientFactory, logger);

        _logger.LogInformation("MagnetSearchService initialized");
    }

    public class MagnetResult
    {
        public string MagnetUrl { get; set; } = "";
        public string? FileSize { get; set; }
    }

    /// <summary>
    /// Dashboard 健康检查：FlareSolverr 是否可达。
    /// </summary>
    public async Task<object> GetFlareSolverrHealthAsync()
    {
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(3);
            // FlareSolverr 根路径返回 200 + JSON；只需确认可达。
            var rootUrl = new Uri(CrawlerSetting.FlareSolverrUrl).GetLeftPart(UriPartial.Authority);
            var response = await client.GetAsync(rootUrl);
            return new { reachable = true, url = CrawlerSetting.FlareSolverrUrl, status = (int)response.StatusCode };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FlareSolverr health check failed");
            return new { reachable = false, url = CrawlerSetting.FlareSolverrUrl, error = ex.Message };
        }
    }

    /// <summary>
    /// Dashboard 健康检查：Scrapling 常驻抓取服务是否可达、会话是否已建立。
    /// </summary>
    public Task<object> GetScraplingHealthAsync() => _scrapling.GetHealthAsync();

    /// <summary>
    /// Search for magnet links on sukebei.nyaa.si by video code
    /// </summary>
    public async Task<List<MagnetResult>> SearchMagnets(string videoCode, CancellationToken ct = default)
    {
        var results = new List<MagnetResult>();

        try
        {
            var searchUrl = $"{NyaaBaseUrl}/?f=0&c=0_0&q={videoCode}";
            _logger.LogInformation("Searching magnets for {Code}: {Url}", videoCode, searchUrl);

            // Use fetch backend (FlareSolverr / Scrapling) to bypass anti-bot
            var html = await FetchByMode(searchUrl, ct: ct);

            if (string.IsNullOrEmpty(html))
            {
                _logger.LogWarning("No HTML returned for {Code}", videoCode);
                return results;
            }

            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var rows = doc.DocumentNode.SelectNodes("//table[@class='table table-bordered table-hover table-striped torrent-list']//tbody//tr");

            if (rows == null)
            {
                _logger.LogWarning("No magnet results found for {Code}, HTML length: {Length}", videoCode, html.Length);
                return results;
            }

            _logger.LogInformation("Found {RowCount} rows for {Code}", rows.Count, videoCode);

            foreach (var row in rows)
            {
                try
                {
                    // Td[2] contains the magnet link
                    var tds = row.SelectNodes(".//td");
                    if (tds == null || tds.Count < 4) continue;

                    var magnetTd = tds[2];
                    var magnetLink = magnetTd.SelectSingleNode(".//a[contains(@href, 'magnet:')]");
                    if (magnetLink == null) continue;

                    var magnetUrl = WebUtility.HtmlDecode(magnetLink.GetAttributeValue("href", ""));
                    if (string.IsNullOrEmpty(magnetUrl)) continue;

                    // Td[3] contains the file size, default to "0KB" if empty or "0 Bytes"
                    var fileSize = tds[3].InnerText.Trim();
                    if (string.IsNullOrEmpty(fileSize) || fileSize == "0 Bytes")
                    {
                        fileSize = "0KB";
                    }

                    results.Add(new MagnetResult
                    {
                        MagnetUrl = magnetUrl,
                        FileSize = fileSize
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to parse magnet row");
                }
            }

            _logger.LogInformation("Found {Count} magnets for {Code}", results.Count, videoCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 用户停止：取消必须透传，不能被下面的宽 catch 吞掉
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error searching magnets for {Code}: {Message}", videoCode, ex.Message);
        }

        return results;
    }

    /// <summary>
    /// 抓取磁力页（sukebei.nyaa.si）。sukebei 当前可直连（实测通、能返回完整磁力表格），
    /// 故优先直连、不依赖 FlareSolverr（独立外部 Docker 服务，掉了会连累磁力搜索全线归零）；
    /// 直连多次失败才退回常驻的 Scrapling 兜底。
    /// </summary>
    private async Task<string> FetchByMode(string url, int maxRetries = 3, CancellationToken ct = default)
    {
        Exception? lastEx = null;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/125.0 Safari/537.36");
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                req.Headers.TryAddWithoutValidation("Referer", "https://nyaa.si/");
                var resp = await _directHttp.SendAsync(req, ct);
                var html = await resp.Content.ReadAsStringAsync(ct);
                if (!string.IsNullOrWhiteSpace(html))
                {
                    _logger.LogInformation("磁力页直连成功 (attempt {Attempt}): length {Length}", attempt, html.Length);
                    return html;
                }
                lastEx = new InvalidOperationException("直连返回空内容");
            }
            catch (Exception ex)
            {
                lastEx = ex;
                _logger.LogWarning(ex, "磁力页直连 attempt {Attempt}/{Max} 失败: {Url}", attempt, maxRetries, url);
            }
            if (attempt < maxRetries)
            {
                await Task.Delay(1000 * attempt, ct);
            }
        }

        _logger.LogWarning("磁力页直连 {Max} 次全失败，退回 Scrapling 兜底: {Url}", maxRetries, url);
        var scraplingHtml = await _scrapling.FetchAsync(url, maxRetries, ct);
        _logger.LogInformation("Got HTML from Scrapling fallback, length: {Length}", scraplingHtml.Length);
        return scraplingHtml;
    }

    /// <summary>
    /// Test search method for saving HTML samples
    /// </summary>
    public async Task<string> TestSearch(string videoCode)
    {
        var searchUrl = $"{NyaaBaseUrl}/?f=0&c=0_0&q={videoCode}";
        return await FetchByMode(searchUrl);
    }

    private bool IsReasonableSize(string size)
    {
        // 统一走 FileSizeParser（§2.3）；解析失败返回 0，必然 < 100MB → false，与原逻辑一致
        var bytes = FileSizeParser.ParseToBytes(size);
        return bytes >= 100 * 1024 * 1024 && bytes <= 20L * 1024 * 1024 * 1024;
    }
}