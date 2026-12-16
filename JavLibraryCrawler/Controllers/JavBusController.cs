using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Models;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class JavBusController : ControllerBase
{
    private readonly JavBusService _javBusService;
    private readonly CrawlService _crawlService;
    private readonly ILogger<JavBusController> _logger;

    public JavBusController(
        JavBusService javBusService,
        CrawlService crawlService,
        ILogger<JavBusController> logger)
    {
        _javBusService = javBusService;
        _crawlService = crawlService;
        _logger = logger;
    }

    /// <summary>
    /// Get updates by page number (uncensored)
    /// </summary>
    /// <param name="page">Page number, default 1</param>
    [HttpGet("updates")]
    public async Task<ActionResult> GetUpdates([FromQuery] int page = 1)
    {
        try
        {
            var result = await _javBusService.GetUpdatesByPage(page);
            return Ok(new
            {
                page = result.CurrentPage,
                total = result.TotalCount,
                videos = result.Videos
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting updates");
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Search video by code - returns detail info
    /// </summary>
    /// <param name="code">Video code</param>
    [HttpGet("search/{code}")]
    public async Task<ActionResult<List<Video>>> SearchByCode(string code)
    {
        try
        {
            var videos = await _crawlService.SearchCodeAcrossSources(code);
            if (videos.Count == 0)
            {
                return NotFound(new { message = $"Video {code} not found" });
            }
            return Ok(videos);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error searching {Code}", code);
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Get video detail by URL
    /// </summary>
    /// <param name="url">Video URL</param>
    [HttpGet("video")]
    public async Task<ActionResult> GetVideoByUrl([FromQuery] string url)
    {
        try
        {
            var video = await _crawlService.VideoByUrlAcrossSources(url);
            if (video == null)
            {
                return NotFound(new { message = "Video not found" });
            }
            return Ok(video);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting video by url");
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Get magnet links for a video code
    /// </summary>
    /// <param name="code">Video code</param>
    [HttpGet("magnets/{code}")]
    public async Task<ActionResult> GetMagnets(string code)
    {
        try
        {
            var magnets = await _javBusService.GetMagnets(code);
            return Ok(new
            {
                code,
                count = magnets.Count,
                magnets
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting magnets for {Code}", code);
            return BadRequest(new { error = ex.Message });
        }
    }
}