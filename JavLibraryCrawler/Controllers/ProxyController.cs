using JavLibraryCrawler.Services;
using Microsoft.AspNetCore.Mvc;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ProxyController : ControllerBase
{
    private readonly ProxySwitchService _proxySwitchService;
    private readonly ILogger<ProxyController> _logger;

    public ProxyController(ProxySwitchService proxySwitchService, ILogger<ProxyController> logger)
    {
        _proxySwitchService = proxySwitchService;
        _logger = logger;
    }

    public class SwitchRequest
    {
        public string Mode { get; set; } = "";
    }

    [HttpPut("switch")]
    public async Task<IActionResult> SwitchProxy([FromBody] SwitchRequest request)
    {
        if (string.IsNullOrEmpty(request.Mode))
        {
            return BadRequest(new { error = "Mode is required" });
        }

        var result = await _proxySwitchService.SwitchProxyGroupAsync(request.Mode);

        if (!result.Success)
        {
            return BadRequest(new { error = result.Error });
        }

        return Ok(new { success = true, mode = result.CurrentMode });
    }

    [HttpGet("status")]
    public async Task<IActionResult> GetStatus()
    {
        var result = await _proxySwitchService.GetProxyStatusAsync();

        if (!result.Success)
        {
            return BadRequest(new { error = result.Error });
        }

        return Ok(new
        {
            success = true,
            groups = result.Groups.Select(g => new
            {
                name = g.Name,
                now = g.Now,
                type = g.Type,
                alive = g.Alive,
                nodes = g.Proxies.Select(n => new
                {
                    name = n.Name,
                    alive = n.Alive,
                    delay = n.Delay
                })
            })
        });
    }
}
