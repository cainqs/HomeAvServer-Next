using JavLibraryCrawler;
using JavLibraryCrawler.Services;
using Managers;
using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 远程桌面客户端（HomeAvDesktop client 模式）专用的「服务器侧」支撑端点：
///   - 客户端本机扫描/读写文件，只向服务器要 DB 元数据（不访问客户端文件）；
///   - 客户端完成本机文件变更后，通知服务器刷新自己的索引（服务器仍只扫描自己配置的盘）。
/// 这些端点位于 /api/client/* 下，沿用 ManagementAuthMiddleware 的条件令牌鉴权。
/// </summary>
public static class ClientBridgeApi
{
    private static readonly object CoverCacheLock = new();
    private static Dictionary<string, string>? _coverCache;
    private static DateTime _coverCacheAt = DateTime.MinValue;

    public static void MapEndpoints(WebApplication app)
    {
        // 卡片库元数据：客户端本机扫描出文件后，把番号带过来换取标题/封面/演员/类型等。
        app.MapPost("/api/client/metadata/playtab", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<CodesRequest>();
            var codes = (body?.Codes ?? new List<string>())
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim().ToUpperInvariant())
                .Distinct()
                .ToList();

            var videos = new List<object>();
            var genres = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var actors = new List<string>();
            var directors = new List<string>();
            var publishers = new List<string>();

            try
            {
                var db = JavLibraryServices.Database;
                if (db != null)
                {
                    if (codes.Count > 0)
                    {
                        var rows = await db.GetVideosFullByCodes(codes);
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var v in rows)
                        {
                            var code = (v.Code ?? "").Trim().ToUpperInvariant();
                            if (code.Length == 0 || !seen.Add(code)) continue;
                            var cover = !string.IsNullOrWhiteSpace(v.PicUrl) ? v.PicUrl : v.CoverImage;
                            videos.Add(new
                            {
                                code = v.Code ?? "",
                                title = v.Title ?? "",
                                actors = v.Actors ?? new List<string>(),
                                director = v.Director ?? "",
                                publisher = v.Publisher ?? "",
                                cover = cover ?? ""
                            });
                            if (v.Genres != null && v.Genres.Count > 0)
                                genres[code] = v.Genres;
                        }
                    }

                    var refData = await db.GetAllReferenceData();
                    actors = refData.Actors ?? new List<string>();
                    directors = refData.Directors ?? new List<string>();
                    publishers = refData.Publishers ?? new List<string>();
                }
            }
            catch (Exception ex)
            {
                // DB 不可用时仍返回空元数据，客户端可先用文件名展示
                Console.WriteLine($"[ClientBridgeApi] playtab metadata error: {ex.Message}");
            }

            return Results.Json(new { videos, genres, actors, directors, publishers });
        });

        // 「选择保留」卡片元数据：只按番号/文件名解析，不访问客户端文件。
        app.MapPost("/api/client/metadata/choosekeep", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<ChooseKeepMetaRequest>();
            var files = body?.Files ?? new List<ChooseKeepMetaItem>();
            var cards = new List<object>();
            foreach (var f in files)
            {
                var originalName = f.Name ?? "";
                var title = originalName;
                var code = "";
                var cover = "";
                if (!string.IsNullOrWhiteSpace(f.AvId))
                {
                    try
                    {
                        (title, code, cover) = await FileManager.ResolveVideoMetaAsync(f.AvId, originalName);
                        if (string.IsNullOrEmpty(code)) code = f.AvId;
                    }
                    catch
                    {
                        // 解析失败保持文件名
                    }
                }
                cards.Add(new { title, code, cover });
            }
            return Results.Json(new { cards });
        });

        // 播放次数（play_history 在服务器 DB）：客户端本机列出最近播放文件后批量取计数。
        app.MapPost("/api/client/metadata/playhistory", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PlayHistoryMetaRequest>();
            var names = (body?.Names ?? new List<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => Path.GetFileName(n))
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var db = JavLibraryServices.Database;
            if (db != null && names.Count > 0)
            {
                var semaphore = new SemaphoreSlim(8);
                await Task.WhenAll(names.Select(async name =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        var count = await db.GetPlayCount(name);
                        if (count > 0)
                        {
                            lock (counts) counts[name] = count;
                        }
                    }
                    catch { }
                    finally { semaphore.Release(); }
                }));
            }
            return Results.Json(new { counts });
        });

        // 补封面：DB 番号→封面 URL 映射（短时缓存，避免客户端每次任务都全表扫描）。
        app.MapPost("/api/client/metadata/covers", async () =>
        {
            Dictionary<string, string>? map = null;
            lock (CoverCacheLock)
            {
                if (_coverCache != null && (DateTime.UtcNow - _coverCacheAt).TotalMinutes < 10)
                    map = _coverCache;
            }
            if (map == null)
            {
                map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var db = JavLibraryServices.Database;
                    if (db != null) map = await db.GetAllCodeCovers();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ClientBridgeApi] covers error: {ex.Message}");
                }
                lock (CoverCacheLock)
                {
                    _coverCache = map;
                    _coverCacheAt = DateTime.UtcNow;
                }
            }
            return Results.Json(new { covers = map });
        });

        // 补封面：DB 无封面 URL 时，由服务器代为联网搜 JavBus/JavLibrary（客户端不直连站点）。
        app.MapPost("/api/client/metadata/site-cover", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<SiteCoverRequest>();
            var code = (body?.Code ?? "").Trim();
            if (code.Length == 0) return Results.Json(new { cover = (string?)null });
            try
            {
                var list = await FileManager.SearchJavBusByCodeAsync(code, ctx.RequestAborted);
                var hit = list?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.PicUrl ?? x.CoverImage));
                if (hit == null)
                {
                    list = await FileManager.SearchJavLibraryByCodeAsync(code, ctx.RequestAborted);
                    hit = list?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.PicUrl ?? x.CoverImage));
                }
                var cover = hit == null ? null : (string.IsNullOrWhiteSpace(hit.PicUrl) ? hit.CoverImage : hit.PicUrl);
                return Results.Json(new { cover });
            }
            catch (Exception ex)
            {
                return Results.Json(new { cover = (string?)null, error = ex.Message });
            }
        });

        // 客户端本机文件变更后，通知服务器刷新「服务器自己的」索引：
        // 清卡片库缓存 + 重扫服务器 AvPlayer + 重扫服务器文件索引（Everything/内置），
        // 不接收、不合并任何客户端驱动器配置，服务器仍只看自己配置的盘。
        app.MapPost("/api/client/notify-rescan", async (HttpContext ctx) =>
        {
            try
            {
                var redis = new RedisClient();
                await redis.DelASync(FileManager.PlayTabFilesRedisKey);
                await redis.DelASync(FileManager.PlayTabFileItemsRedisKey);
            }
            catch { }

            try
            {
                var scanner = AvPlayerService.CurrentScanner;
                if (scanner != null)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await scanner.ScanAsync(); }
                        catch (Exception ex) { Console.WriteLine($"[ClientBridgeApi] avplayer rescan error: {ex.Message}"); }
                    });
                }
            }
            catch { }

            try
            {
                var sync = ctx.RequestServices.GetService<AvFileSyncService>();
                if (sync != null)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await sync.ScanSourceAsync(AvFileSources.Everything, "客户端文件变更通知", CancellationToken.None); }
                        catch (Exception ex) { Console.WriteLine($"[ClientBridgeApi] avfiles rescan error: {ex.Message}"); }
                    });
                }
            }
            catch { }

            return Results.Json(new { ok = true });
        });
    }

    private sealed class CodesRequest
    {
        public List<string>? Codes { get; set; }
    }

    private sealed class ChooseKeepMetaRequest
    {
        public List<ChooseKeepMetaItem>? Files { get; set; }
    }

    private sealed class ChooseKeepMetaItem
    {
        public string? AvId { get; set; }
        public string? Name { get; set; }
    }

    private sealed class PlayHistoryMetaRequest
    {
        public List<string>? Names { get; set; }
    }

    private sealed class SiteCoverRequest
    {
        public string? Code { get; set; }
    }
}
