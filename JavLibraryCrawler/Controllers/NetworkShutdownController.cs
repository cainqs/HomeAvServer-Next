using JavLibraryCrawler.Models;
using JavLibraryCrawler.Services;
using Microsoft.AspNetCore.Mvc;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class NetworkShutdownController : ControllerBase
{
    private readonly NetworkShutdownService _shutdownService;
    private readonly ILogger<NetworkShutdownController> _logger;

    public NetworkShutdownController(
        NetworkShutdownService shutdownService,
        ILogger<NetworkShutdownController> logger)
    {
        _shutdownService = shutdownService;
        _logger = logger;
    }

    [HttpPost("shutdown")]
    public async Task<IActionResult> Shutdown([FromBody] NetworkShutdownRequest request)
    {
        // Validation
        if (string.IsNullOrWhiteSpace(request.Host))
            return BadRequest(new { error = "Host is required" });

        if (string.IsNullOrWhiteSpace(request.Username))
            return BadRequest(new { error = "Username is required" });

        if (string.IsNullOrWhiteSpace(request.Password))
            return BadRequest(new { error = "Password is required" });

        var result = await _shutdownService.ShutdownAsync(
            request.Host, request.Port, request.Username,
            request.Password, request.Os, request.Force, request.Reboot, request.DelayMinutes);

        if (!result.Success)
            return BadRequest(new { error = result.Error });

        return Ok(new { success = true, message = "Shutdown command sent", commandOutput = result.CommandOutput });
    }
}