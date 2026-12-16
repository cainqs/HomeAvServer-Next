using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Models;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class JavLibraryController : ControllerBase
{
    private readonly JavLibraryService _javLibraryService;
    private readonly CrawlService _crawlService;
    private readonly ILogger<JavLibraryController> _logger;

    public JavLibraryController(JavLibraryService javLibraryService, CrawlService crawlService, ILogger<JavLibraryController> logger)
    {
        _javLibraryService = javLibraryService;
        _crawlService = crawlService;
        _logger = logger;
    }

    /// <summary>
    /// 获取更新列表（分页）
    /// </summary>
    /// <param name="page">页码，默认1</param>
    [HttpGet("updates")]
    public async Task<ActionResult<VideoPageResult>> GetUpdates([FromQuery] int page = 1)
    {
        if (page < 1) page = 1;
        _logger.LogInformation("Getting updates, page: {Page}", page);
        var result = await _javLibraryService.GetUpdatesByPage(page);
        return Ok(result);
    }

    /// <summary>
    /// 获取最新更新（第一页）
    /// </summary>
    [HttpGet("latest")]
    public async Task<ActionResult<VideoPageResult>> GetLatest()
    {
        _logger.LogInformation("Getting latest updates");
        var result = await _javLibraryService.GetLatestUpdates();
        return Ok(result);
    }

    /// <summary>
    /// 按番号搜索 - 返回详情页信息
    /// </summary>
    /// <param name="code">番号，如 vdd-100</param>
    [HttpGet("search/{code}")]
    public async Task<ActionResult<List<Video>>> SearchByCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return BadRequest("Code cannot be empty");
        }

        _logger.LogInformation("Searching by code across sources: {Code}", code);
        var videos = await _crawlService.SearchCodeAcrossSources(code);

        if (videos.Count == 0)
        {
            return NotFound(new { message = $"Video with code '{code}' not found" });
        }

        return Ok(videos);
    }

    /// <summary>
    /// 按番号搜索（GET参数方式）
    /// </summary>
    [HttpGet("search")]
    public async Task<ActionResult<List<Video>>> Search([FromQuery] string code)
    {
        return await SearchByCode(code);
    }

    /// <summary>
    /// 调试：获取原始HTML
    /// </summary>
    [HttpGet("debug/html")]
    public async Task<ActionResult> GetRawHtml([FromQuery] string? url = null)
    {
        string targetUrl = url ?? "https://www.javlibrary.com/cn/vl_update.php";
        _logger.LogInformation("Getting raw HTML for: {Url}", targetUrl);
        var html = await _javLibraryService.GetRawHtml(targetUrl);
        return Content(html, "text/html; charset=utf-8");
    }

    /// <summary>
    /// 调试：获取列表页信息
    /// </summary>
    [HttpGet("debug/list")]
    public async Task<ActionResult> DebugList([FromQuery] int page = 1)
    {
        string url = $"https://www.javlibrary.com/cn/vl_update.php?page={page}";
        var (html, _, _) = await _javLibraryService.FetchUrlDebug(url);
        return Content(html, "text/html; charset=utf-8");
    }
}