using Microsoft.AspNetCore.Mvc;

namespace JavLibraryCrawler.Controllers;

/// <summary>
/// 抓取方式运行时配置接口（仪表盘「抓取方式」卡片）。
/// 读写持久化到二进制旁的 fetcher-config.json（FetcherConfigStore），保存后立即生效。
/// </summary>
[ApiController]
[Route("api/fetcher-config")]
public class FetcherConfigController : ControllerBase
{
    /// <summary>读取当前抓取方式配置。</summary>
    [HttpGet]
    public ActionResult Get()
    {
        return Ok(Current());
    }

    /// <summary>保存抓取方式（FlareSolverr / Scrapling）。</summary>
    [HttpPost]
    public ActionResult Save([FromBody] FetcherConfigRequest? request)
    {
        if (request == null ||
            !Enum.TryParse<CrawlerFetchMode>(request.FetchMode, ignoreCase: true, out var mode) ||
            !Enum.IsDefined(typeof(CrawlerFetchMode), mode))
        {
            return BadRequest(new { error = "fetchMode 只能是 flareSolverr 或 scrapling" });
        }

        FetcherConfigStore.Save(mode);
        return Ok(Current());
    }

    private static object Current() => new
    {
        fetchMode = CrawlerSetting.FetchMode.ToString().ToLowerInvariant(),
        scraplingUrl = CrawlerSetting.ScraplingUrl,
        flareSolverrUrl = CrawlerSetting.FlareSolverrUrl,
    };
}

/// <summary>保存抓取方式的请求体。</summary>
public class FetcherConfigRequest
{
    public string? FetchMode { get; set; }
}
