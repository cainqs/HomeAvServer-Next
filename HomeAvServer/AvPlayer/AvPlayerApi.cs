using Managers;
using Managers.Helper;
using Managers.Models;
using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace HomeAvServer.AvPlayer;

public class AvPlayerApi
{
    private readonly VideoScanner _scanner;
    private string _routePrefix = "";

    // 番号 → (标题, 封面) 进程内缓存，避免同一番号反复查询 DB / 搜索
    private static readonly ConcurrentDictionary<string, (string Title, string Cover)> _coverCache = new();

    public AvPlayerApi(VideoScanner scanner)
    {
        _scanner = scanner;
    }

    public void MapEndpoints(WebApplication app, string prefix = "")
    {
        _routePrefix = (prefix ?? "").TrimEnd('/');

        // ── Server status ──
        app.MapGet(_routePrefix + "/api/status", () =>
        {
            var videos = _scanner.GetVideos();
            return Results.Json(new
            {
                status = "running",
                uptime = Environment.TickCount64 / 1000.0,
                videoCount = videos.Count,
                folderCount = _scanner.GetFolders().Count,
                scannedAt = _scanner.GetScannedAt()?.ToString("o"),
                version = "1.0.0"
            });
        });

        // ── Folder list ──
        app.MapGet(_routePrefix + "/api/folders", (string? minSize) =>
        {
            var sizeFilter = long.TryParse(minSize, out var s) ? s : 0;
            var folders = _scanner.GetFolders();
            if (sizeFilter > 0)
            {
                var filtered = folders.Select(f => new
                {
                    f.Index,
                    f.Label,
                    f.Path,
                    count = _scanner.GetVideos(f.Index, sizeFilter).Count
                });
                return Results.Json(filtered);
            }
            return Results.Json(folders);
        });

        // ── Video list (paginated) ──
        app.MapGet(_routePrefix + "/api/videos", (string? folder, string? page, string? pageSize, string? minSize) =>
        {
            var sizeFilter = long.TryParse(minSize, out var s) ? s : 0;
            var folderIndex = int.TryParse(folder, out var fi) ? fi : (int?)null;
            var videos = _scanner.GetVideos(folderIndex, sizeFilter);

            var total = videos.Count;
            var size = Math.Max(1, Math.Min(int.TryParse(pageSize, out var ps) ? ps : 100, 1000));
            var p = Math.Max(1, int.TryParse(page, out var pg) ? pg : 1);
            var totalPages = (int)Math.Ceiling((double)total / size);
            var start = (p - 1) * size;
            var pageVideos = videos.Skip(start).Take(size);

            var data = pageVideos.Select(v => new
            {
                v.Id,
                v.Name,
                v.Filename,
                v.Ext,
                v.Size,
                v.Mtime,
                v.FolderIndex,
                v.FolderLabel
            });

            return Results.Json(new { data, total, page = p, pageSize = size, totalPages });
        });

        // ── Resolve a local file path to its scanner id (web-play of arbitrary local files) ──
        app.MapGet(_routePrefix + "/api/videos/resolve", (HttpContext context) =>
        {
            var path = context.Request.Query["path"].ToString();
            if (string.IsNullOrWhiteSpace(path))
            {
                return Results.Json(new { error = "path is required" }, statusCode: 400);
            }

            string target;
            try
            {
                target = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }

            var video = _scanner.GetVideos().FirstOrDefault(v =>
                string.Equals(v.Path, target, StringComparison.OrdinalIgnoreCase));
            if (video == null)
            {
                return Results.Json(new { error = "文件不在扫描库中" }, statusCode: 404);
            }

            return Results.Json(new { id = video.Id, name = video.Name, filename = video.Filename });
        });

        // ── Video search ──
        app.MapGet(_routePrefix + "/api/search", (string? q, string? minSize) =>
        {
            var sizeFilter = long.TryParse(minSize, out var s) ? s : 0;
            var results = _scanner.SearchVideos(q, sizeFilter);

            var data = results.Select(v => new
            {
                v.Id,
                v.Name,
                v.Filename,
                v.Ext,
                v.Size,
                v.Mtime,
                v.FolderIndex,
                v.FolderLabel
            });

            return Results.Json(new { data, total = results.Count, query = q ?? "" });
        });

        // ── Random videos ──
        app.MapGet(_routePrefix + "/api/random", (string? count, string? minSize) =>
        {
            var c = Math.Min(int.TryParse(count, out var cnt) ? cnt : 25, 100);
            var sizeFilter = long.TryParse(minSize, out var s) ? s : 0;
            var allVideos = _scanner.GetVideos(null, sizeFilter);

            if (allVideos.Count == 0)
            {
                return Results.Json(new { data = Array.Empty<object>(), total = 0 });
            }

            // Fisher-Yates shuffle (first n elements)
            var pool = allVideos.ToArray();
            var rng = Random.Shared;
            var n = Math.Min(c, pool.Length);
            for (int i = 0; i < n; i++)
            {
                var j = i + rng.Next(pool.Length - i);
                (pool[i], pool[j]) = (pool[j], pool[i]);
            }

            var selected = pool.Take(n).Select(v => new
            {
                v.Id,
                v.Name,
                v.Filename,
                v.Ext,
                v.Size,
                v.Mtime,
                v.FolderIndex,
                v.FolderLabel
            });

            return Results.Json(new { data = selected, total = allVideos.Count });
        });

        // ── Batch cover lookup (番号 → DB, fallback JavLibrary/JavBus) ──
        app.MapPost(_routePrefix + "/api/covers", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<CoverRequest>();
            var ids = (body?.Ids ?? new List<int>())
                .Where(id => id >= 0)
                .Distinct()
                .Take(300)
                .ToList();

            var results = new Dictionary<int, object>();

            foreach (var id in ids)
            {
                var video = _scanner.GetVideoById(id);
                if (video == null) continue;

                var code = Utility.AvCodeRegex.Match(video.Name).Value.ToUpperInvariant();
                var title = "";
                var cover = "";

                // 封面优先用本地落盘的同名 .jpg / .jpeg / .png（秒开）
                // URL 带路径/大小/时间派生的版本号：扫描重排 ID 后同一 id 指向不同视频时不会命中浏览器旧缓存
                var hasLocal = Utility.ResolveLocalCoverPath(video.Path) != null;
                if (hasLocal) cover = $"/cover/{id}?v={CoverVersion(video)}";

                if (!string.IsNullOrEmpty(code))
                {
                    if (_coverCache.TryGetValue(code, out var cached))
                    {
                        title = cached.Title;
                        if (!hasLocal) cover = cached.Cover; // 回退远程封面 URL
                    }
                    else
                    {
                        (title, _, var remoteCover) = await FileManager.ResolveVideoMetaAsync(code);
                        _coverCache[code] = (title, remoteCover);
                        if (!hasLocal) cover = remoteCover;
                    }
                }

                results[id] = new { code, title, cover };
            }

            return Results.Json(new { results });
        });

        // ── 本地封面（落盘的同名 .jpg，供卡片库秒开） ──
        app.MapGet(_routePrefix + "/cover/{id}", (int id, HttpContext context) =>
        {
            var video = _scanner.GetVideoById(id);
            if (video == null) return Results.NotFound();
            var jpg = Utility.ResolveLocalCoverPath(video.Path);
            if (jpg == null) return Results.NotFound();
            var contentType = jpg.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            // 版本号已随 URL 变化；仍给较短缓存并允许按 Last-Modified 重新验证，避免同名封面替换后长期不更新
            context.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.File(jpg, contentType);
        });

        // ── Refresh scan ──
        app.MapPost(_routePrefix + "/api/refresh", async () =>
        {
            try
            {
                await _scanner.ScanAsync();
                var videos = _scanner.GetVideos();
                return Results.Json(new
                {
                    success = true,
                    videoCount = videos.Count,
                    folderCount = _scanner.GetFolders().Count,
                    scannedAt = _scanner.GetScannedAt()?.ToString("o")
                });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = "Scan failed", detail = ex.Message }, statusCode: 500);
            }
        });

        // ── Full playlist (streaming M3U) ──
        app.MapGet(_routePrefix + "/api/playlist", (HttpContext context, string? folder, string? minSize) =>
        {
            var sizeFilter = long.TryParse(minSize, out var s) ? s : 0;
            var folderIndex = int.TryParse(folder, out var fi) ? fi : (int?)null;
            var videos = _scanner.GetVideos(folderIndex, sizeFilter);

            return WriteM3uStream(context, videos, "playlist.m3u");
        });

        // ── Search playlist (streaming M3U) ──
        app.MapGet(_routePrefix + "/api/playlist/search", (HttpContext context, string? q, string? minSize) =>
        {
            var sizeFilter = long.TryParse(minSize, out var s) ? s : 0;
            var videos = _scanner.SearchVideos(q, sizeFilter);

            return WriteM3uStream(context, videos, "search_result.m3u");
        });

        // ── Random playlist (streaming M3U) ──
        app.MapGet(_routePrefix + "/api/playlist/random", (HttpContext context, string? count, string? minSize) =>
        {
            var c = Math.Min(int.TryParse(count, out var cnt) ? cnt : 25, 100);
            var sizeFilter = long.TryParse(minSize, out var s) ? s : 0;
            var allVideos = _scanner.GetVideos(null, sizeFilter);

            var pool = allVideos.ToArray();
            var rng = Random.Shared;
            var n = Math.Min(c, pool.Length);
            for (int i = 0; i < n; i++)
            {
                var j = i + rng.Next(pool.Length - i);
                (pool[i], pool[j]) = (pool[j], pool[i]);
            }
            var videos = pool.Take(n).ToList();

            return WriteM3uStream(context, videos, "random.m3u");
        });

        // ── Single video playlist ──
        app.MapGet(_routePrefix + "/api/playlist/{id}", (HttpContext context, int id) =>
        {
            var video = _scanner.GetVideoById(id);
            if (video == null)
            {
                return Results.Json(new { error = "Video not found" }, statusCode: 404);
            }

            var host = $"{context.Request.Scheme}://{context.Request.Host}";
            var token = AvPlayerSetting.AuthToken;
            var streamUrl = $"{host}{_routePrefix}/stream/{video.Id}";
            if (!string.IsNullOrEmpty(token))
            {
                streamUrl += $"?token={Uri.EscapeDataString(token)}";
            }

            var m3u = $"#EXTM3U UTF8\n#EXTINF:0,{video.Name}\n{streamUrl}\n";

            var filename = $"video_{id}.m3u";
            var isIOS = IsIOS(context.Request);
            context.Response.ContentType = "audio/x-mpegurl";
            context.Response.Headers.ContentDisposition = isIOS
                ? $"inline; filename=\"{filename}\""
                : $"attachment; filename=\"{filename}\"";

            return Results.Text(m3u, "audio/x-mpegurl");
        });
    }

    private IResult WriteM3uStream(HttpContext context, List<VideoInfo> videos, string filename)
    {
        var isIOS = IsIOS(context.Request);
        context.Response.ContentType = isIOS ? "audio/x-mpegurl" : "application/octet-stream";
        context.Response.Headers.ContentDisposition = isIOS
            ? $"inline; filename=\"{filename}\""
            : $"attachment; filename=\"{filename}\"";

        var host = $"{context.Request.Scheme}://{context.Request.Host}";
        var token = AvPlayerSetting.AuthToken;

        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U UTF8");
        foreach (var video in videos)
        {
            sb.AppendLine($"#EXTINF:0,{video.Name}");
            var url = $"{host}{_routePrefix}/stream/{video.Id}";
            if (!string.IsNullOrEmpty(token))
            {
                url += $"?token={Uri.EscapeDataString(token)}";
            }
            sb.AppendLine(url);
        }

        return Results.Text(sb.ToString(), context.Response.ContentType);
    }

    /// <summary>本地封面 URL 版本号（FNV-1a：路径 + 大小 + mtime），ID 重排后 URL 随之变化。</summary>
    private static string CoverVersion(VideoInfo video)
    {
        var key = video.Path + "|" + video.Size.ToString() + "|" + video.Mtime;
        uint hash = 2166136261;
        foreach (var ch in key)
        {
            hash ^= ch;
            hash *= 16777619;
        }
        return hash.ToString("x8");
    }

    private static bool IsIOS(HttpRequest request)
    {
        var ua = (request.Headers.UserAgent.ToString() ?? "").ToLowerInvariant();
        return ua.Contains("iphone") || ua.Contains("ipad") || ua.Contains("ipod");
    }
}

public class CoverRequest
{
    public List<int>? Ids { get; set; }
}