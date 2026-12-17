using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Services;
using System.Net;
using System.Net.Sockets;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ImageProxyController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ImageProxyController> _logger;

    public ImageProxyController(IHttpClientFactory httpClientFactory, ILogger<ImageProxyController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// 代理图片请求，解决防盗链问题 - 从数据库获取并转换
    /// </summary>
    /// <param name="path">图片路径，如 pics/cover/xxx.jpg</param>
    /// <param name="code">影片番号，用于构造 Referer</param>
    [HttpGet("{*path}")]
    public async Task<IActionResult> GetImage(string path, [FromQuery] string? code = null)
    {
        if (string.IsNullOrEmpty(path))
        {
            return BadRequest("Path is required");
        }

        // Decode the path if URL encoded
        try
        {
            path = Uri.UnescapeDataString(path);
        }
        catch { }

        path = path.TrimStart('/');
        var imageUrl = $"https://www.javbus.com/{path}";
        var referer = !string.IsNullOrEmpty(code) ? $"https://www.javbus.com/{code.ToUpper()}" : "https://www.javbus.com/";

        try
        {
            var cached = await CoverImageCache.GetAsync(imageUrl, referer, HttpContext.RequestAborted);
            if (cached == null)
            {
                _logger.LogWarning("Failed to fetch image: {Url}", imageUrl);
                return StatusCode(502);
            }
            return File(cached.Value.Bytes, cached.Value.ContentType);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching image: {Url}", imageUrl);
            return StatusCode(502);
        }
    }
}