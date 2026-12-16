using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace JavLibraryCrawler.Services;

/// <summary>
/// FlareSolverr 统一客户端（§2.3-3）：封装 request.get 提交 + status/solution 校验 +
/// cookie/UA 解析 + 重试退避，替代 JavLibraryService / JavBusService / MagnetSearchService
/// 三份重复的 FetchWithFlareSolverr。各 service 保留自身的 Redis 副作用与返回形态。
/// </summary>
public class FlareSolverrClient
{
    private const string FlareSolverrUrl = "http://127.0.0.1:9099/v1";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;

    public FlareSolverrClient(IHttpClientFactory httpClientFactory, ILogger logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// 提交 request.get，校验并解析响应，失败时按 2s×attempt 退避重试。
    /// 全部重试耗尽后抛异常。
    /// </summary>
    public async Task<FlareSolverrResult> RequestAsync(string url, int maxRetries = 3, CancellationToken ct = default)
    {
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                _logger.LogInformation("Using FlareSolverr (attempt {Attempt}/{MaxRetries})...", attempt, maxRetries);

                var request = new
                {
                    cmd = "request.get",
                    url = url,
                    maxTimeout = 60000
                };

                var json = JsonConvert.SerializeObject(request);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                var flareSolverrClient = _httpClientFactory.CreateClient();
                flareSolverrClient.Timeout = TimeSpan.FromMinutes(2);
                var response = await flareSolverrClient.PostAsync(FlareSolverrUrl, content, ct);
                var responseBody = await response.Content.ReadAsStringAsync();

                var result = JsonConvert.DeserializeObject<JObject>(responseBody);

                if (result?["status"]?.ToString() != "ok")
                {
                    string error = result?["message"]?.ToString() ?? "Unknown error";
                    throw new Exception($"FlareSolverr error: {error}");
                }

                var solution = result?["solution"];
                if (solution == null)
                {
                    throw new Exception("No solution in FlareSolverr response");
                }

                return FlareSolverrResult.FromSolution(solution);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户停止：取消必须透传，不能被重试 catch 吞掉
                throw;
            }
            catch (Exception ex) when (attempt < maxRetries)
            {
                _logger.LogWarning(ex, "FlareSolverr attempt {Attempt} failed, retrying...", attempt);
                await Task.Delay(2000 * attempt, ct);
            }
        }

        throw new Exception($"FlareSolverr failed after {maxRetries} attempts");
    }
}

/// <summary>
/// FlareSolverr solution 解析结果。Cookies 为 null 表示响应无 cookies 数组
/// （调用方据此区分「无数组」与「数组存在但为空」，两处 Redis 保存策略不同）。
/// </summary>
public class FlareSolverrResult
{
    public string Html { get; set; } = "";
    public Dictionary<string, string>? Cookies { get; set; }

    /// <summary>
    /// 原始值透传：null = 响应无 userAgent 字段；"" = 字段存在但为空。
    /// 保留二者区别以忠实还原各 service 的 `?? GetDefaultUserAgent()` 与「非空才存」逻辑。
    /// </summary>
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
                string name = cookie["name"]?.ToString() ?? "";
                string value = cookie["value"]?.ToString() ?? "";
                if (!string.IsNullOrEmpty(name))
                {
                    result.Cookies[name] = value;
                }
            }
        }

        return result;
    }
}
