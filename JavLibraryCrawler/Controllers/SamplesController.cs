using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class SamplesController : ControllerBase
{
    private readonly JavLibraryService _javLibraryService;
    private readonly MagnetSearchService _magnetSearchService;
    private readonly ILogger<SamplesController> _logger;

    public SamplesController(
        JavLibraryService javLibraryService,
        MagnetSearchService magnetSearchService,
        ILogger<SamplesController> logger)
    {
        _javLibraryService = javLibraryService;
        _magnetSearchService = magnetSearchService;
        _logger = logger;
    }

    /// <summary>
    /// 保存页面HTML样本
    /// </summary>
    [HttpPost("save")]
    public async Task<ActionResult> SaveSample([FromQuery] string name, [FromQuery] string? url = null)
    {
        try
        {
            if (string.IsNullOrEmpty(url))
            {
                return BadRequest("URL is required");
            }

            var (html, _, _) = await _javLibraryService.FetchUrlDebug(url);

            var samplesPath = Path.Combine(Directory.GetCurrentDirectory(), "Tests", "HtmlSamples");
            Directory.CreateDirectory(samplesPath);

            var filePath = Path.Combine(samplesPath, $"{name}.html");
            await System.IO.File.WriteAllTextAsync(filePath, html);

            _logger.LogInformation("Saved HTML sample: {Name} to {Path}", name, filePath);

            return Ok(new { message = $"Saved {name}.html", length = html.Length });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save sample");
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// 获取所有样本列表
    /// </summary>
    [HttpGet]
    public ActionResult GetSamples()
    {
        var samplesPath = Path.Combine(Directory.GetCurrentDirectory(), "Tests", "HtmlSamples");
        Directory.CreateDirectory(samplesPath);

        var samples = Directory.GetFiles(samplesPath, "*.html")
            .Select(f => new
            {
                name = Path.GetFileNameWithoutExtension(f),
                size = new FileInfo(f).Length,
                modified = new FileInfo(f).LastWriteTime
            })
            .ToList();

        return Ok(samples);
    }

    /// <summary>
    /// 获取样本内容
    /// </summary>
    [HttpGet("{name}")]
    public ActionResult GetSample(string name)
    {
        var samplesPath = Path.Combine(Directory.GetCurrentDirectory(), "Tests", "HtmlSamples");
        var filePath = Path.Combine(samplesPath, $"{name}.html");

        if (!System.IO.File.Exists(filePath))
        {
            return NotFound(new { message = $"Sample {name} not found" });
        }

        var html = System.IO.File.ReadAllText(filePath);
        return Content(html, "text/html; charset=utf-8");
    }

    /// <summary>
    /// 预设保存常用页面
    /// </summary>
    [HttpPost("save-presets")]
    public async Task<ActionResult> SavePresets()
    {
        var results = new List<object>();

        try
        {
            // 1. 列表页
            var (listHtml, _, _) = await _javLibraryService.FetchUrlDebug("https://www.javlibrary.com/cn/vl_update.php");
            await SaveSampleToFile("update_list", listHtml);
            results.Add(new { name = "update_list", length = listHtml.Length });

            // 2. 详情页
            var (detailHtml, _, _) = await _javLibraryService.FetchUrlDebug("https://www.javlibrary.com/cn/javmefif6u.html");
            await SaveSampleToFile("video_detail", detailHtml);
            results.Add(new { name = "video_detail", length = detailHtml.Length });

            // 3. 搜索结果页
            var (searchHtml, _, _) = await _javLibraryService.FetchUrlDebug("https://www.javlibrary.com/cn/vl_searchbyid.php?keyword=vdd-100");
            await SaveSampleToFile("search_result", searchHtml);
            results.Add(new { name = "search_result", length = searchHtml.Length });

            // 4. sukebei搜索结果页
            var sukebeiHtml = await _magnetSearchService.TestSearch("vdd-100");
            await SaveSampleToFile("sukebei_search", sukebeiHtml);
            results.Add(new { name = "sukebei_search", length = sukebeiHtml.Length });

            return Ok(results);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save presets");
            return BadRequest(new { error = ex.Message, results });
        }
    }

    private async Task SaveSampleToFile(string name, string html)
    {
        var samplesPath = Path.Combine(Directory.GetCurrentDirectory(), "Tests", "HtmlSamples");
        Directory.CreateDirectory(samplesPath);
        var filePath = Path.Combine(samplesPath, $"{name}.html");
        await System.IO.File.WriteAllTextAsync(filePath, html);
    }
}