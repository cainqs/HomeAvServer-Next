using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Services;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ImageProxyController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ImageProxyController> _logger;
    private readonly DatabaseService _databaseService;
    // JavBus 图片 URL -> 已验证可用的同番号备用封面 URL（其它来源，如 JavLibrary 抓到的 DMM 封面）。
    // JavBus 的 /pics/cover/ 图片对新片经常 404，命中后直接取备用图，避免每次都重试失效的 JavBus 地址。
    private static readonly ConcurrentDictionary<string, string> FallbackUrls = new();

    public ImageProxyController(IHttpClientFactory httpClientFactory, ILogger<ImageProxyController> logger, DatabaseService databaseService)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _databaseService = databaseService;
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
        var ct = HttpContext.RequestAborted;

        try
        {
            // 之前已确认该 JavBus 图片失效并找到备用封面：直接取备用图
            if (FallbackUrls.TryGetValue(imageUrl, out var knownFallback))
            {
                var known = await CoverImageCache.GetAsync(knownFallback, RefererFor(knownFallback), ct);
                if (known != null) return File(known.Value.Bytes, known.Value.ContentType);
            }

            var cached = await CoverImageCache.GetAsync(imageUrl, referer, ct);
            if (cached != null) return File(cached.Value.Bytes, cached.Value.ContentType);

            // 兜底：JavBus 封面 404 时，用同番号其它来源（JavLibrary 抓到的 DMM 封面）代替
            if (!string.IsNullOrWhiteSpace(code))
            {
                var fallbackUrl = await _databaseService.GetAlternateCoverUrlAsync(code);
                if (!string.IsNullOrWhiteSpace(fallbackUrl))
                {
                    var alt = await CoverImageCache.GetAsync(fallbackUrl, RefererFor(fallbackUrl), ct);
                    if (alt != null)
                    {
                        FallbackUrls[imageUrl] = fallbackUrl;
                        _logger.LogInformation("JavBus cover unavailable, using fallback for {Code}: {Url}", code, fallbackUrl);
                        return File(alt.Value.Bytes, alt.Value.ContentType);
                    }
                }
            }

            _logger.LogWarning("Failed to fetch image: {Url}", imageUrl);
            return StatusCode(502);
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

    private static string RefererFor(string url)
    {
        try
        {
            var uri = new Uri(url);
            return $"{uri.Scheme}://{uri.Host}/";
        }
        catch
        {
            return "";
        }
    }
}