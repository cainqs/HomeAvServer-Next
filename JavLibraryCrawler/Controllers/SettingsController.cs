using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Models;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class SettingsController : ControllerBase
{
    private readonly DatabaseService _databaseService;
    private readonly ILogger<SettingsController> _logger;

    public SettingsController(DatabaseService databaseService, ILogger<SettingsController> logger)
    {
        _databaseService = databaseService;
        _logger = logger;
    }

    /// <summary>
    /// 保存 Cookie (替代 SaveJavCookie / SaveJavBusCookie)
    /// </summary>
    [HttpPost("cookie")]
    public async Task<ActionResult<bool>> SaveCookie([FromBody] CookieSaveRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Website))
        {
            return BadRequest("Website is required");
        }

        if (string.IsNullOrWhiteSpace(request.Content))
        {
            return BadRequest("Content is required");
        }

        // Validate website value
        if (request.Website != "JavLibrary" && request.Website != "JavBus")
        {
            return BadRequest("Website must be 'JavLibrary' or 'JavBus'");
        }

        var result = await _databaseService.SaveCookie(request.Website, request.Content);
        return Ok(result);
    }
}
