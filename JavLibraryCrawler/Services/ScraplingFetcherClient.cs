using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace JavLibraryCrawler.Services;

/// <summary>
/// Scrapling 常驻抓取服务（fetcher_server.py）统一客户端。服务端是多 worker 进程池
/// （<see cref="CrawlerSetting.ScraplingWorkers"/> 个独立 headless 会话，端口从 ScraplingUrl 起、跳过
/// FlareSolverr 端口），客户端按「最闲优先」把请求负载均衡到空闲 worker，失败自动换 worker 重试。
/// 与 FlareSolverrClient 同构，供 JavLibraryService / JavBusService / MagnetSearchService 在
/// <see cref="CrawlerSetting.FetchMode"/> 为 Scrapling 时使用。方法签名与单 worker 时代一致，调用方零改动。
/// </summary>
public class ScraplingFetcherClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;
    private readonly string[] _urls;
    private readonly int[] _inFlight;

    public ScraplingFetcherClient(IHttpClientFactory httpClientFactory, ILogger logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;

        // worker 端口来自 CrawlerSetting.ScraplingWorkerPorts（与服务端同源，跳过 FlareSolverr 端口）
        var baseUri = new Uri(CrawlerSetting.ScraplingUrl);
        var ports = CrawlerSetting.ScraplingWorkerPorts;
        _urls = new string[ports.Length];
        _inFlight = new int[ports.Length];
        for (int i = 0; i < ports.Length; i++)
        {
            _urls[i] = $"{baseUri.Scheme}://{baseUri.Host}:{ports[i]}";
        }
    }

    /// <summary>选 in-flight 最少的 worker 并占位（返回 worker 下标）。</summary>
    private int PickWorker()
    {
        int best = 0;
        for (int i = 1; i < _inFlight.Length; i++)
        {
            if (_inFlight[i] < _inFlight[best]) best = i;
        }
        Interlocked.Increment(ref _inFlight[best]);
        return best;
    }

    /// <summary>
    /// 请求抓取服务返回目标页 HTML。每 attempt 换一个最闲 worker；服务端 HTTP 200 但目标页非 200
    /// （含 429 限流）、空内容、或服务端异常，均按 2s×attempt 退避重试；全部重试耗尽后抛异常。
    /// 用户停止的取消透传，不被重试吞掉（与 FlareSolverrClient 一致）。
    /// </summary>
    public async Task<string> FetchAsync(string url, int maxRetries = 3, CancellationToken ct = default)
    {
        Exception? lastEx = null;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            var worker = PickWorker();
            try
            {
                _logger.LogInformation(
                    "Using Scrapling fetcher worker {Worker} ({WorkerUrl}, attempt {Attempt}/{MaxRetries})...",
                    worker, _urls[worker], attempt, maxRetries);

                var client = _httpClientFactory.CreateClient();
                // 首次请求需解 Cloudflare 挑战（约 20s）+ network_idle 等待，比普通请求长
                client.Timeout = TimeSpan.FromMinutes(2);

                var fetchUrl = $"{_urls[worker]}/fetch?url={Uri.EscapeDataString(url)}";
                var response = await client.GetAsync(fetchUrl, ct);
                var responseBody = await response.Content.ReadAsStringAsync(ct);

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    _logger.LogWarning("Scrapling fetcher worker {Worker} returned HTTP {Status}", worker, response.StatusCode);
                    throw new Exception($"Scrapling fetcher HTTP {(int)response.StatusCode}");
                }

                var result = JsonConvert.DeserializeObject<JObject>(responseBody);
                int targetStatus = result?["status"]?.Value<int>() ?? 0;
                string html = result?["html"]?.ToString() ?? "";

                if (targetStatus != 200)
                {
                    // 目标页 429 限流 / 403 被拦等：交给重试退避
                    _logger.LogWarning("Scrapling target page returned {Status}, retrying...", targetStatus);
                    throw new Exception($"Scrapling target page HTTP {targetStatus}");
                }

                if (string.IsNullOrWhiteSpace(html))
                {
                    _logger.LogWarning("Scrapling returned empty HTML, retrying...");
                    throw new Exception("Scrapling returned empty HTML");
                }

                return html;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户停止：取消必须透传，不能被下面的宽 catch 吞掉
                throw;
            }
            catch (Exception ex) when (attempt < maxRetries)
            {
                lastEx = ex;
                _logger.LogWarning(ex, "Scrapling fetcher worker {Worker} attempt {Attempt} failed, retrying...", worker, attempt);
                await Task.Delay(2000 * attempt, ct);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight[worker]);
            }
        }

        throw new Exception($"Scrapling fetch failed after {maxRetries} attempts", lastEx);
    }

    /// <summary>
    /// 健康检查：探测全部 worker，聚合可达/就绪状态（Dashboard 使用）。顶层字段
    /// reachable/url/ready/pid/status 与单 worker 时代兼容，另附 workers 数组与 readyCount。
    /// </summary>
    public async Task<object> GetHealthAsync()
    {
        var tasks = _urls.Select(async url =>
        {
            try
            {
                var client = _httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(3);
                var response = await client.GetAsync($"{url}/health");
                var body = await response.Content.ReadAsStringAsync();
                var json = JsonConvert.DeserializeObject<JObject>(body);

                return new
                {
                    url,
                    reachable = true,
                    ready = json?["ready"]?.Value<bool>() ?? false,
                    pid = json?["pid"]?.Value<int>(),
                    status = (int)response.StatusCode,
                    error = ""
                };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scrapling health check failed for {Url}", url);
                return new
                {
                    url,
                    reachable = false,
                    ready = false,
                    pid = (int?)null,
                    status = 0,
                    error = ex.Message
                };
            }
        });

        var all = await Task.WhenAll(tasks);
        var healthy = all.Where(r => r.reachable).ToArray();

        return new
        {
            reachable = healthy.Length > 0,
            url = CrawlerSetting.ScraplingUrl,
            ready = healthy.Length == _urls.Length && healthy.All(r => r.ready),
            pid = healthy.FirstOrDefault()?.pid,
            status = healthy.Length > 0 ? 200 : 0,
            readyCount = healthy.Count(r => r.ready),
            total = _urls.Length,
            workers = all
        };
    }
}
