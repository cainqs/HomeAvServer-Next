using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Controllers;

/// <summary>
/// Dashboard 汇总接口：返回各组件连接情况与子服务地址。
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class DashboardController : ControllerBase
{
    private readonly RedisCacheService _redis;
    private readonly DatabaseService _db;
    private readonly BarkPushService _bark;
    private readonly MagnetSearchService _magnet;
    private readonly EverythingService _everything;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IHostPowerGate? _powerGate;

    public DashboardController(
        RedisCacheService redis,
        DatabaseService db,
        BarkPushService bark,
        MagnetSearchService magnet,
        EverythingService everything,
        IHttpClientFactory httpClientFactory,
        IEnumerable<IHostPowerGate>? powerGates = null)
    {
        _redis = redis;
        _db = db;
        _bark = bark;
        _magnet = magnet;
        _everything = everything;
        _httpClientFactory = httpClientFactory;
        _powerGate = powerGates?.FirstOrDefault();
    }

    [HttpGet("status")]
    public async Task<IActionResult> Status()
    {
        // Windows 媒体主机离线（已启用远程电源在线检测）时，Everything/本地文件服务不可达，
        // 直接给出离线原因，避免等待 Everything HTTP 超时。
        var hostOffline = _powerGate != null && _powerGate.IsMonitoringEnabled
            ? await _powerGate.GetOfflineInfoAsync()
            : null;

        // 并行探测，避免某个组件挂掉拖慢整个 dashboard。
        var redisTask = _redis.GetHealthAsync();
        var dbTask = _db.GetHealthAsync();
        var barkTask = _bark.GetHealthAsync();
        var builtinTask = _magnet.GetBuiltinHealthAsync();
        var flareTask = GetFlareSolverrHealthAsync();
        Task<object> everythingTask = hostOffline != null
            ? Task.FromResult<object>(new
            {
                reachable = false,
                url = EverythingService.UseBuiltin ? "内置文件系统搜索" : CrawlerSetting.EverythingBaseUrl,
                hostOffline = true,
                error = hostOffline.Reason
            })
            : _everything.GetHealthAsync();

        await Task.WhenAll(redisTask, dbTask, barkTask, builtinTask, flareTask, everythingTask);

        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var javLibrarySession = _redis.GetJavLibrarySessionInfo();
        var services = new[]
        {
            new { name = "Web 应用（门户 + 管理 API + /av）", url = baseUrl },
            new { name = "内置抓取浏览器", url = "本机 Chrome/Edge（CDP 按需启动）" },
            new { name = "Redis", url = CrawlerSetting.RedisConnection },
            new { name = "PostgreSQL", url = $"{CrawlerSetting.DbHost}:{CrawlerSetting.DbPort}" },
            new { name = "Bark 推送", url = CrawlerSetting.BarkUrl },
            new { name = "搜索", url = EverythingService.UseBuiltin ? "内置文件系统搜索" : CrawlerSetting.EverythingBaseUrl }
        };

        return Ok(new
        {
            timestamp = DateTime.UtcNow.ToString("o"),
            javlibrary = new
            {
                steps = StepStrings(CrawlerSetting.JavLibrarySteps),
                session = javLibrarySession
            },
            javbus = new { steps = StepStrings(CrawlerSetting.JavBusSteps) },
            flareSolverrUrl = CrawlerSetting.FlareSolverrUrl ?? "",
            flareSolverr = await flareTask,
            redis = await redisTask,
            db = await dbTask,
            bark = await barkTask,
            builtin = await builtinTask,
            everything = await everythingTask,
            services
        });
    }

    /// <summary>
    /// 当前应用（引擎进程）的系统资源占用，供仪表盘实时展示与趋势图使用。
    /// </summary>
    [HttpGet("resources")]
    public IActionResult Resources()
    {
        return Ok(AppResourceMonitor.Sample());
    }

    /// <summary>
    /// 通过 Everything 搜索文件（Dashboard 上的 Everything 卡片）
    /// </summary>
    [HttpGet("everything-search")]
    public async Task<IActionResult> EverythingSearch([FromQuery] string? query, [FromQuery] int limit = 100)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return BadRequest(new { error = "query is required" });
        }

        // Windows 主机离线：本地文件搜索依赖 Everything/SMB 挂载，立即返回明确提示而不是等待枚举超时
        if (_powerGate != null && _powerGate.IsMonitoringEnabled)
        {
            var offline = await _powerGate.GetOfflineInfoAsync();
            if (offline != null)
                return StatusCode(503, new { error = $"{offline.Reason}，无法搜索本地文件；请先唤醒主机" });
        }

        var hits = await _everything.Search(query.Trim(), Math.Clamp(limit, 1, 500));
        return Ok(hits);
    }

    /// <summary>
    /// 通过 Bark 推送一条消息（Dashboard 上的手动发送）。
    /// 可选 targets（可多选）：如 ["device1"]、["device1","device2"]、["all"]；省略 = 默认目标（device1）。
    /// </summary>
    [HttpPost("bark-send")]
    public async Task<IActionResult> BarkSend([FromBody] BarkSendRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Body))
        {
            return BadRequest(new { error = "body is required" });
        }

        var title = string.IsNullOrWhiteSpace(request.Title) ? "HomeAvServer" : request.Title;
        var results = await _bark.SendAsync(title, request.Body, request.Targets);
        var success = results.Any(r => r.Ok);
        return Ok(new
        {
            success,
            results = results.Select(r => new { target = r.Target, ok = r.Ok, status = r.Status, error = r.Error })
        });
    }

    public class BarkSendRequest
    {
        public string? Title { get; set; }
        public string Body { get; set; } = "";
        /// <summary>发送目标（Bark key 名称），可多选；为空 = 默认目标（device1）；["all"] = 全部。</summary>
        public List<string>? Targets { get; set; }
    }

    private async Task<object> GetFlareSolverrHealthAsync()
    {
        var url = (CrawlerSetting.FlareSolverrUrl ?? "").Trim();
        if (url.Length == 0)
            return new { configured = false, reachable = false, url = "", status = 0, error = "" };
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return new { configured = true, reachable = false, url, status = 0, error = "地址格式无效" };
            var root = uri.GetLeftPart(UriPartial.Authority);
            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(3);
            using var resp = await client.GetAsync(root);
            return new
            {
                configured = true,
                reachable = resp.IsSuccessStatusCode,
                url,
                status = (int)resp.StatusCode,
                error = resp.IsSuccessStatusCode ? "" : "HTTP " + (int)resp.StatusCode
            };
        }
        catch (Exception ex)
        {
            return new { configured = true, reachable = false, url, status = 0, error = ex.Message };
        }
    }

    private static List<string> StepStrings(SourceFetchStep[] steps)
    {
        var list = new List<string>(3);
        for (var i = 0; i < 3; i++)
        {
            var st = steps != null && i < steps.Length ? steps[i] : SourceFetchStep.Fail;
            list.Add(st switch
            {
                SourceFetchStep.Direct => "direct",
                SourceFetchStep.FlareSolverr => "flaresolverr",
                _ => "fail"
            });
        }
        return list;
    }

}
