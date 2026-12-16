using System.Text.Json.Serialization;

namespace JavLibraryCrawler.Services;

/// <summary>单个 Bark 目标的发送结果（Dashboard / API 返回用）。</summary>
public class BarkSendResult
{
    [JsonPropertyName("target")]
    public string Target { get; set; } = "";
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }
    [JsonPropertyName("status")]
    public int? Status { get; set; }
    [JsonPropertyName("error")]
    public string Error { get; set; }
}

/// <summary>
/// Bark 推送服务（多设备多 key）。
/// <para>
/// 配置：<c>Crawler:BarkUrl</c> + <c>Crawler:BarkKeys</c>（名称 → device_key，如 device1=设备A、device2=设备B）
/// + <c>Crawler:BarkDefaultKey</c>（默认 "device1"）。旧配置 <c>Crawler:BarkKey</c> 仍兼容，映射到默认目标。
/// </para>
/// <para>
/// 发送目标（代码里可指定）：
/// <c>PushAsync(title, body)</c> → 默认目标（device1）；
/// <c>PushAsync(title, body, "device2")</c> → 指定单个/多个目标；
/// <c>PushAsync(title, body, "all")</c> 或 <c>PushToAllAsync(title, body)</c> → 全部已配置目标。
/// </para>
/// </summary>
public class BarkPushService
{
    /// <summary>特殊目标名：发送给全部已配置的 key。</summary>
    public const string AllTarget = "all";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<BarkPushService> _logger;

    public BarkPushService(IHttpClientFactory httpClientFactory, ILogger<BarkPushService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private static string DefaultTargetName
        => string.IsNullOrWhiteSpace(CrawlerSetting.BarkDefaultKey) ? "device1" : CrawlerSetting.BarkDefaultKey;

    /// <summary>已配置的目标名称列表（只含名称，不含 key 值）；默认目标排在最前。</summary>
    public static List<string> ConfiguredTargets()
    {
        var def = DefaultTargetName;
        return (CrawlerSetting.BarkKeys ?? new Dictionary<string, string>())
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .Select(kv => kv.Key)
            .OrderBy(name => Same(name, def) ? 0 : 1)
            .ToList();
    }

    /// <summary>默认发送目标名称（默认 "device1"）。</summary>
    public static string DefaultTarget => DefaultTargetName;

    private static bool IsAll(string name)
        => string.Equals(name, AllTarget, StringComparison.OrdinalIgnoreCase) || name == "*";

    private static bool Same(string a, string b)
        => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>解析目标 → (名称, device_key) 列表；未知目标写入 results（ok=false）。</summary>
    private static List<KeyValuePair<string, string>> ResolveTargets(IEnumerable<string> targets, List<BarkSendResult> results)
    {
        var keys = (CrawlerSetting.BarkKeys ?? new Dictionary<string, string>())
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .ToList();

        var requested = (targets ?? Enumerable.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (requested.Count == 0) requested.Add(DefaultTargetName);

        var list = new List<KeyValuePair<string, string>>();
        foreach (var name in requested)
        {
            if (IsAll(name))
            {
                foreach (var kv in keys)
                    if (!list.Any(x => Same(x.Key, kv.Key))) list.Add(kv);
                continue;
            }
            var hit = keys.FirstOrDefault(kv => Same(kv.Key, name));
            if (hit.Key != null)
            {
                if (!list.Any(x => Same(x.Key, hit.Key))) list.Add(hit);
            }
            else
            {
                results.Add(new BarkSendResult { Target = name, Ok = false, Error = "未配置的 Bark key" });
            }
        }
        return list;
    }

    /// <summary>
    /// 不依赖 DI 的直接发送入口（Management API / 配置页测试用）。
    /// targets 为空 → 默认目标；包含 "all"/"*" → 全部已配置目标。
    /// </summary>
    public static async Task<List<BarkSendResult>> SendDirectAsync(string title, string body, IEnumerable<string> targets = null)
    {
        var results = new List<BarkSendResult>();
        var baseUrl = (CrawlerSetting.BarkUrl ?? "").Trim().TrimEnd('/');
        var toSend = ResolveTargets(targets, results);

        if (toSend.Count == 0)
        {
            if (results.Count == 0)
                results.Add(new BarkSendResult { Target = DefaultTargetName, Ok = false, Error = "未配置 Bark key" });
            return results;
        }
        if (string.IsNullOrEmpty(baseUrl))
        {
            foreach (var kv in toSend)
                results.Add(new BarkSendResult { Target = kv.Key, Ok = false, Error = "Bark 服务器地址未配置" });
            return results;
        }

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        foreach (var kv in toSend)
        {
            try
            {
                var url = $"{baseUrl}/push?device_key={Uri.EscapeDataString(kv.Value)}" +
                          $"&title={Uri.EscapeDataString(title ?? "")}&body={Uri.EscapeDataString(body ?? "")}";
                var response = await client.PostAsync(url, null);
                results.Add(new BarkSendResult
                {
                    Target = kv.Key,
                    Ok = response.IsSuccessStatusCode,
                    Status = (int)response.StatusCode,
                    Error = response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}"
                });
            }
            catch (Exception ex)
            {
                results.Add(new BarkSendResult { Target = kv.Key, Ok = false, Error = ex.Message });
            }
        }
        return results;
    }

    /// <summary>
    /// 发送并返回每个目标的结果（Dashboard / API 用）。
    /// targets 为空 → 默认目标（device1）；"all" → 全部。
    /// </summary>
    public Task<List<BarkSendResult>> SendAsync(string title, string body, IEnumerable<string> targets = null)
        => SendDirectAsync(title, body, targets);

    /// <summary>
    /// 发送推送。targets 可省略（默认目标 device1），或指定一个/多个目标名，或 "all" 全部发送。
    /// </summary>
    public async Task PushAsync(string title, string body, params string[] targets)
    {
        if (string.IsNullOrEmpty(CrawlerSetting.BarkUrl) || ConfiguredTargets().Count == 0)
        {
            _logger.LogWarning("Bark 未配置（Crawler:BarkUrl/BarkKeys 为空），跳过推送");
            return;
        }

        var results = await SendDirectAsync(title, body, targets);
        foreach (var r in results)
        {
            if (r.Ok) _logger.LogInformation("Bark push sent: {Title} -> {Target}", title, r.Target);
            else _logger.LogWarning("Bark push failed: {Title} -> {Target}: {Error}", title, r.Target, r.Error);
        }
    }

    /// <summary>发送给全部已配置的 key（等价于 PushAsync(title, body, "all")）。</summary>
    public Task PushToAllAsync(string title, string body)
        => PushAsync(title, body, AllTarget);

    public async Task PushCrawlStarted(int pageCount, string startTime)
    {
        var title = "🔄 开始爬取";
        var body = $"📄 页数: {pageCount} 页\n🌐 网站: javlibrary.com\n⏰ 开始时间: {startTime}";
        await PushAsync(title, body);
    }

    public async Task PushCrawlCompleted(TimeSpan duration, int videosUpdated, int videosWithMagnets, int totalMagnets)
    {
        var title = "✅ 爬取完成";
        var body = $"⏱️ 用时: {duration.TotalMinutes:F1} 分钟\n📹 更新影片: {videosUpdated} 部\n🧲 有磁力: {videosWithMagnets} 部\n🔗 磁力总数: {totalMagnets} 个";
        await PushAsync(title, body);
    }

    /// <summary>
    /// Dashboard 健康检查：Bark 服务是否可达 + 已配置的目标名称（不返回 key 值）。
    /// </summary>
    public async Task<object> GetHealthAsync()
    {
        var targets = ConfiguredTargets();
        var defaultKey = DefaultTargetName;
        var url = (CrawlerSetting.BarkUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(url))
        {
            return new { reachable = false, url, targets, defaultKey, configured = targets.Count > 0, error = "Bark 服务器地址未配置" };
        }
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(3);
            var response = await client.GetAsync($"{url}/ping");
            return new { reachable = true, url, status = (int)response.StatusCode, targets, defaultKey, configured = targets.Count > 0 };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bark health check failed");
            return new { reachable = false, url, targets, defaultKey, configured = targets.Count > 0, error = ex.Message };
        }
    }
}
