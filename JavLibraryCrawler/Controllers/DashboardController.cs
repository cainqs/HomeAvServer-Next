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

    public DashboardController(
        RedisCacheService redis,
        DatabaseService db,
        BarkPushService bark,
        MagnetSearchService magnet,
        EverythingService everything)
    {
        _redis = redis;
        _db = db;
        _bark = bark;
        _magnet = magnet;
        _everything = everything;
    }

    [HttpGet("status")]
    public async Task<IActionResult> Status()
    {
        // 并行探测，避免某个组件挂掉拖慢整个 dashboard。
        var redisTask = _redis.GetHealthAsync();
        var dbTask = _db.GetHealthAsync();
        var barkTask = _bark.GetHealthAsync();
        var flareTask = _magnet.GetFlareSolverrHealthAsync();
        var scraplingTask = _magnet.GetScraplingHealthAsync();
        var everythingTask = _everything.GetHealthAsync();

        await Task.WhenAll(redisTask, dbTask, barkTask, flareTask, scraplingTask, everythingTask);

        var host = Request.Host.Host;
        var services = new[]
        {
            new { name = "门户 Portal", url = $"http://{host}:3000" },
            new { name = "管理 API Management", url = $"http://{host}:3200" },
            new { name = "AvPlayer", url = $"http://{host}:3100" },
            new { name = "FlareSolverr", url = CrawlerSetting.FlareSolverrUrl },
            new { name = "Scrapling", url = CrawlerSetting.ScraplingUrl },
            new { name = "Redis", url = CrawlerSetting.RedisConnection },
            new { name = "PostgreSQL", url = $"{CrawlerSetting.DbHost}:{CrawlerSetting.DbPort}" },
            new { name = "Bark 推送", url = CrawlerSetting.BarkUrl },
            new { name = "Everything", url = CrawlerSetting.EverythingBaseUrl }
        };

        return Ok(new
        {
            timestamp = DateTime.UtcNow.ToString("o"),
            fetchMode = CrawlerSetting.FetchMode.ToString().ToLowerInvariant(),
            redis = await redisTask,
            db = await dbTask,
            bark = await barkTask,
            flaresolverr = await flareTask,
            scrapling = await scraplingTask,
            everything = await everythingTask,
            services
        });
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
}
