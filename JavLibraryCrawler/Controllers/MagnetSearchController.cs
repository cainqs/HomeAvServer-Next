using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class MagnetSearchController : ControllerBase
{
    private readonly MagnetSearchService _magnetSearchService;
    private readonly ILogger<MagnetSearchController> _logger;

    public MagnetSearchController(
        MagnetSearchService magnetSearchService,
        ILogger<MagnetSearchController> logger)
    {
        _magnetSearchService = magnetSearchService;
        _logger = logger;
    }

    /// <summary>
    /// 搜索磁力链接
    /// </summary>
    /// <param name="code">影片番号</param>
    [HttpGet("{code}")]
    public async Task<ActionResult> SearchMagnets(string code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return BadRequest(new { error = "Code is required" });
        }

        try
        {
            _logger.LogInformation("Searching magnets for {Code}", code);
            var results = await _magnetSearchService.SearchMagnets(code);

            return Ok(new
            {
                code,
                count = results.Count,
                magnets = results.Select(m => new
                {
                    url = m.MagnetUrl,
                    size = m.FileSize
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error searching magnets for {Code}", code);
            return BadRequest(new { error = ex.Message });
        }
    }
}