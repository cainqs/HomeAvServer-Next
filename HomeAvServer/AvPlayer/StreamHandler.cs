using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using System.Security.Cryptography;
using System.Text;

namespace HomeAvServer.AvPlayer;

public class StreamHandler
{
    private readonly VideoScanner _scanner;
    private static readonly FileExtensionContentTypeProvider _contentTypeProvider = new();

    public StreamHandler(VideoScanner scanner)
    {
        _scanner = scanner;
    }

    public void MapStreamEndpoint(WebApplication app, string prefix = "")
    {
        var p = (prefix ?? "").TrimEnd('/');
        var route = string.IsNullOrEmpty(p) ? "/stream/{id}" : $"{p}/stream/{{id}}";
        app.MapGet(route, HandleStream);
    }

    private IResult HandleStream(int id, HttpContext context)
    {
        // 配置了 AvPlayer:AuthToken 时，流地址必须带 token=?（AvPlayerApi 生成的 m3u 会附上）。
        // 未配置则照旧放行——保持历史 LAN 直连播放行为。
        var expected = AvPlayerSetting.AuthToken;
        if (!string.IsNullOrEmpty(expected))
        {
            var provided = context.Request.Query["token"].ToString();
            var ok = !string.IsNullOrEmpty(provided)
                     && provided.Length == expected.Length
                     && CryptographicOperations.FixedTimeEquals(
                         Encoding.UTF8.GetBytes(provided),
                         Encoding.UTF8.GetBytes(expected));
            if (!ok)
            {
                return Results.Json(new { error = "未授权" }, statusCode: StatusCodes.Status401Unauthorized);
            }
        }

        var video = _scanner.GetVideoById(id);
        if (video == null)
        {
            return Results.Json(new { error = "Video not found" }, statusCode: 404);
        }

        if (!File.Exists(video.Path))
        {
            return Results.Json(new { error = "File not found on disk" }, statusCode: 404);
        }

        if (!_contentTypeProvider.TryGetContentType(video.Path, out var contentType))
        {
            contentType = "application/octet-stream";
        }

        // enableRangeProcessing: true lets ASP.NET Core handle Range / 206 / 416 / HEAD /
        // Content-Range itself, and it streams the file through SendFileAsync — which on
        // Windows maps to the OS TransmitFile (zero-copy), matching Node's sendfile path.
        return Results.File(video.Path, contentType, enableRangeProcessing: true);
    }
}
