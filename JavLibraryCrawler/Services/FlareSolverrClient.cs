using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace JavLibraryCrawler.Services;

/// <summary>
/// FlareSolverr 组件统一客户端（兼容非 Next 版本的 /v1 request.get 协议）。
/// 地址来自 CrawlerSetting.FlareSolverrUrl（配置中心可填本机或局域网 Docker 实例，如 http://127.0.0.1:9099/v1）；
/// 留空时调用直接抛错，由来源策略决定是否失败。
/// </summary>
public class FlareSolverrClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private string? _sessionId;

    public FlareSolverrClient(IHttpClientFactory httpClientFactory, ILogger logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<FlareSolverrResult> RequestAsync(string url, int maxRetries = 3, CancellationToken ct = default)
    {
        var endpoint = (CrawlerSetting.FlareSolverrUrl ?? "").Trim();
        if (endpoint.Length == 0)
            throw new InvalidOperationException("未配置 FlareSolverr 组件地址（请在配置中心「抓取与爬虫 → FlareSolverr 组件地址」填写）");

        // 复用同一个 FlareSolverr 浏览器会话（sessions.create）：首次解完 Cloudflare 后后续详情页直接复用 cookie，
        // 避免每个页面都启动新浏览器 + 重新挑战（旧逻辑每个详情页 20~60 秒，一页几十个视频会非常慢）。
        await _sessionGate.WaitAsync(ct);
        try
        {
            Exception lastEx = null;
            for (int attempt = 1; attempt <= maxRetries; attempt++)
            {
                try
                {
                    var session = await EnsureSessionAsync(endpoint, ct);
                    _logger.LogInformation("Using FlareSolverr ({Endpoint}, session={Session}, attempt {Attempt}/{MaxRetries})...",
                        endpoint, string.IsNullOrEmpty(session) ? "one-shot" : session, attempt, maxRetries);

                    var payload = new Dictionary<string, object>
                    {
                        ["cmd"] = "request.get",
                        ["url"] = url,
                        ["maxTimeout"] = 120000
                    };
                    if (!string.IsNullOrEmpty(session))
                    {
                        payload["session"] = session;
                        payload["session_ttl_minutes"] = 30; // 防止异常退出后浏览器 session 永久泄漏
                    }

                    var json = JsonConvert.SerializeObject(payload);
                    using var content = new StringContent(json, Encoding.UTF8, "application/json");

                    var client = _httpClientFactory.CreateClient();
                    client.Timeout = TimeSpan.FromMinutes(3);
                    using var response = await client.PostAsync(endpoint, content, ct);
                    var responseBody = await response.Content.ReadAsStringAsync(ct);

                    var result = JsonConvert.DeserializeObject<JObject>(responseBody);
                    if (result?["status"]?.ToString() != "ok")
                    {
                        var error = result?["message"]?.ToString() ?? $"HTTP {(int)response.StatusCode}";
                        if (!string.IsNullOrEmpty(session))
                        {
                            _sessionId = null; // 下次重试重建会话，避免卡死在失效浏览器上
                            await DestroySessionAsync(endpoint, session, ct);
                        }
                        throw new Exception($"FlareSolverr error: {error}");
                    }

                    var solution = result?["solution"];
                    if (solution == null) throw new Exception("No solution in FlareSolverr response");
                    return FlareSolverrResult.FromSolution(solution);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    var staleSession = _sessionId;
                    if (!string.IsNullOrEmpty(staleSession))
                    {
                        _sessionId = null;
                        await DestroySessionAsync(endpoint, staleSession, CancellationToken.None);
                    }
                    if (attempt >= maxRetries) break;
                    _logger.LogWarning(ex, "FlareSolverr attempt {Attempt} failed, retrying...", attempt);
                    await Task.Delay(2000 * attempt, ct);
                }
            }

            throw new Exception($"FlareSolverr failed after {maxRetries} attempts: {lastEx?.Message}", lastEx);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task DestroySessionAsync(string endpoint, string session, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(session)) return;
        try
        {
            using var content = new StringContent(JsonConvert.SerializeObject(new { cmd = "sessions.destroy", session }), Encoding.UTF8, "application/json");
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            using var _ = await client.PostAsync(endpoint, content, ct);
            _logger.LogInformation("FlareSolverr session destroyed: {Session}", session);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to destroy FlareSolverr session {Session}", session);
        }
    }

    private async Task<string> EnsureSessionAsync(string endpoint, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_sessionId)) return _sessionId;
        try
        {
            using var content = new StringContent("{\"cmd\":\"sessions.create\"}", Encoding.UTF8, "application/json");
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            using var response = await client.PostAsync(endpoint, content, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            var obj = JsonConvert.DeserializeObject<JObject>(body);
            if (obj?["status"]?.ToString() == "ok")
            {
                var sid = obj["session"]?.ToString();
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    _sessionId = sid;
                    _logger.LogInformation("FlareSolverr session created: {Session}", sid);
                    return sid;
                }
            }
            _logger.LogWarning("FlareSolverr sessions.create failed, fallback to one-shot requests: {Body}", body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FlareSolverr sessions.create error, fallback to one-shot requests");
        }
        return null;
    }
}

public class FlareSolverrResult
{
    public string Html { get; set; } = "";
    public Dictionary<string, string>? Cookies { get; set; }
    public string? UserAgent { get; set; }

    public static FlareSolverrResult FromSolution(JToken solution)
    {
        var result = new FlareSolverrResult
        {
            Html = solution["response"]?.ToString() ?? "",
            UserAgent = solution["userAgent"]?.ToString()
        };

        var cookies = solution["cookies"] as JArray;
        if (cookies != null)
        {
            result.Cookies = new Dictionary<string, string>();
            foreach (var cookie in cookies)
            {
                var name = cookie["name"]?.ToString() ?? "";
                var value = cookie["value"]?.ToString() ?? "";
                if (!string.IsNullOrEmpty(name)) result.Cookies[name] = value;
            }
        }
        return result;
    }
}
