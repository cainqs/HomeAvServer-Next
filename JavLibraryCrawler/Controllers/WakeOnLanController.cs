using JavLibraryCrawler.Models;
using JavLibraryCrawler.Services;
using Microsoft.AspNetCore.Mvc;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class WakeOnLanController : ControllerBase
{
    private readonly WakeOnLanService _wolService;
    private readonly ILogger<WakeOnLanController> _logger;

    public WakeOnLanController(WakeOnLanService wolService, ILogger<WakeOnLanController> logger)
    {
        _wolService = wolService;
        _logger = logger;
    }

    [HttpPost("wake")]
    public async Task<IActionResult> Wake([FromBody] WakeOnLanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.MacAddress))
            return BadRequest(new { error = "MacAddress is required" });

        var broadcast = string.IsNullOrWhiteSpace(request.BroadcastAddress)
            ? CrawlerSetting.WolBroadcast
            : request.BroadcastAddress;

        if (string.IsNullOrWhiteSpace(broadcast))
            return BadRequest(new { error = "BroadcastAddress is required" });

        var result = await _wolService.SendMagicPacketAsync(
            request.MacAddress, broadcast, request.Port);

        if (!result.Success)
            return BadRequest(new { error = result.Error });

        return Ok(new { success = true, message = $"Magic packet sent to {request.MacAddress}" });
    }
}