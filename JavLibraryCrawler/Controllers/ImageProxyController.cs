using Microsoft.AspNetCore.Mvc;
using System.Net;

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
            var handler = new HttpClientHandler();
            var client = new HttpClient(handler);
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            client.Timeout = TimeSpan.FromSeconds(15);

            // First visit the page to get cookies
            if (!string.IsNullOrEmpty(code))
            {
                try { await client.GetAsync($"https://www.javbus.com/{code.ToUpper()}"); } catch { }
            }

            // Then fetch the image with referer
            using var request = new HttpRequestMessage(HttpMethod.Get, imageUrl);
            request.Headers.Referrer = new Uri(referer);
            var response = await client.SendAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                // Try with different referer
                request.Headers.Referrer = new Uri("https://www.javbus.com/");
                response = await client.SendAsync(request);
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to fetch image: {Url}, status: {Status}", imageUrl, response.StatusCode);
                return Redirect(imageUrl); // Fallback to direct URL
            }

            var contentType = response.Content.Headers.ContentType?.ToString() ?? "image/jpeg";
            var imageBytes = await response.Content.ReadAsByteArrayAsync();

            return File(imageBytes, contentType);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching image: {Url}", imageUrl);
            return Redirect(imageUrl); // Fallback to direct URL
        }
    }
}