using JavLibraryCrawler;
using JavLibraryCrawler.Services;
using Managers.Helper;
using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.IO.Compression;

namespace HomeAvServer.AvPlayer;

public class ManagementService : IDisposable
{
    private WebApplication? _app;
    private Task? _shutdownTask;
    private CancellationTokenSource? _cts;
    private bool _disposed;
    private AvPlayerService? _avPlayer;
    private readonly ConcurrentDictionary<string, DateTime> _lastSeen = new(StringComparer.Ordinal);
    private static readonly TimeSpan ActiveWindow = TimeSpan.FromMinutes(5);

    /// <summary>统一端口模式：挂载 AvPlayer 的 API/流（/av 前缀）到同一 Kestrel。</summary>
    public void AttachAvPlayer(AvPlayerService avPlayer) => _avPlayer = avPlayer;

    public async Task StartAsync()
    {
        _cts = new CancellationTokenSource();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{ManagementSetting.Host}:{ManagementSetting.Port}");
        // 降低日志体积：ASP.NET Core 默认 Information 会把每个 HTTP 请求写成 7–8 行，
        // 高频轮询场景下 engine.log 单日可达数百 MB。框架请求日志降为 Warning，Kestrel 断开警告降为 Error；
        // 应用层（爬虫/DB/启动）日志保持默认级别。
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Error);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

        // 注册 javlibrary 全部服务（API + 网页 + 后台定时任务）
        builder.Services.AddJavLibrary();
        // Windows 主机在线门禁（把唯一的 PowerControlService 暴露给 JavLibraryCrawler 后台服务）
        builder.Services.AddSingleton<IHostPowerGate, PowerHostGate>();
        // 115 网盘 AV 扫描器（供 AvFileSyncService 写入 Redis avfiles 索引）
        builder.Services.AddSingleton<ICloudAvScanner, D115AvScanner>();
        // 响应压缩：手机经 Tailscale / 慢网络访问时，门户 JS/CSS/JSON 体积可缩小约 3–5 倍。
        // 只压缩文本类响应；视频流（video/*、application/octet-stream）与 SSE（text/event-stream）不在列表内，不压缩。
        builder.Services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
            options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[]
            {
                "text/javascript", "application/javascript", "application/json", "text/css", "text/html", "image/svg+xml"
            });
        });
        builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
        builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

        var app = builder.Build();
        app.UseResponseCompression();

        // 条件鉴权：部署配置了 AvPlayer:AuthToken（非空）时保护所有 /api/*，未配置则不拦截。
        // 必须放在 MapJavLibraryEndpoints / MapEndpoints 之前，中间件才能排在路由映射前面。
        app.Use(ManagementAuthMiddleware.Create());

        // 在线用户跟踪 + /api/dashboard/connections（原 PortalService 本地端点，统一端口后并入）
        app.Use(async (ctx, next) =>
        {
            var ip = ctx.Connection.RemoteIpAddress?.ToString();
            if (!string.IsNullOrEmpty(ip)) _lastSeen[ip] = DateTime.UtcNow;

            var path = ctx.Request.Path.Value ?? "/";
            if (path.Equals("/api/dashboard/connections", StringComparison.OrdinalIgnoreCase))
            {
                var cutoff = DateTime.UtcNow - ActiveWindow;
                foreach (var kv in _lastSeen)
                {
                    if (kv.Value < cutoff) _lastSeen.TryRemove(kv.Key, out _);
                }
                var active = _lastSeen.Where(kv => kv.Value >= cutoff).Select(kv => kv.Key).OrderBy(x => x).ToList();
                await ctx.Response.WriteAsJsonAsync(new
                {
                    activeConnections = active.Count,
                    clients = active,
                    windowSeconds = (int)ActiveWindow.TotalSeconds
                });
                return;
            }
            await next();
        });

        // Serve management UI static files from wwwroot/manage
        var managePath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "manage");
        if (Directory.Exists(managePath))
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(managePath),
                ServeUnknownFileTypes = false
            });
        }

        // Serve ffmpeg thumbnails (duplicate-tab thumbnail compare) at /thumbs
        var thumbnailPath = FolderSetting.ThumbnailLocation;
        if (Directory.Exists(thumbnailPath))
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(thumbnailPath),
                RequestPath = "/thumbs",
                ServeUnknownFileTypes = false
            });
        }

        // ── 统一门户静态资源（原 PortalService 的 wwwroot/portal，直接由本 Kestrel 托管）──
        var portalRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot", "portal");
        if (Directory.Exists(portalRoot))
        {
            app.UseDefaultFiles(new DefaultFilesOptions
            {
                FileProvider = new PhysicalFileProvider(portalRoot)
            });
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(portalRoot),
                OnPrepareResponse = staticCtx =>
                {
                    var path = staticCtx.Context.Request.Path.Value ?? "";
                    if (path.EndsWith("index.html", StringComparison.OrdinalIgnoreCase) || path == "/")
                        staticCtx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                    else if (path.Contains("/assets/", StringComparison.OrdinalIgnoreCase))
                        staticCtx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                }
            });
        }

        // 挂载 javlibrary 中间件与路由（/api/* + /crawler 网页 + Swagger）
        app.MapJavLibraryEndpoints();

        // Map management API
        var api = new ManagementApi();
        api.MapEndpoints(app);

        // 统一端口：AvPlayer API + /av/stream/{id}（原 3100 服务）
        _avPlayer?.MapEndpoints(app, "/av");

        // SPA fallback：非文件、非 API/AV 路径回退到门户 index.html（深链接 /db、/config 等）
        app.MapFallback(async ctx =>
        {
            var p = ctx.Request.Path.Value ?? "/";
            if (p.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
                || p.Equals("/av", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("/av/", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("/thumbs", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                await ctx.Response.WriteAsync("Not Found");
                return;
            }
            var portalIndex = Path.Combine(portalRoot, "index.html");
            if (File.Exists(portalIndex))
            {
                var bytes = await File.ReadAllBytesAsync(portalIndex, _cts.Token);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength = bytes.Length;
                ctx.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                await ctx.Response.Body.WriteAsync(bytes, _cts.Token);
                return;
            }
            var legacyIndex = Path.Combine(AppContext.BaseDirectory, "wwwroot", "manage", "index.html");
            if (File.Exists(legacyIndex))
            {
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.SendFileAsync(legacyIndex, _cts.Token);
                return;
            }
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsync("Portal UI not found");
        });

        // Start Kestrel
        app.StartAsync(_cts.Token).GetAwaiter().GetResult();

        // 初始化 javlibrary 服务定位器 + 启动后台定时任务（DB/Redis 不可达时不阻塞启动）
        try
        {
            JavLibraryServices.Initialize(app.Services);
            JavLibraryRegistration.StartBackgroundServices(app.Services);
        }
        catch (Exception ex)
        {
            Log.Debug($"JavLibrary services init error: {ex.Message}");
        }

        // 挂载自愈看门狗：盘「未挂载 → 已挂载」边沿时清缓存 + 重扫（双端共享逻辑见 DriveMountWatchService）
        _ = Task.Run(() => DriveMountWatchService.Run(_cts.Token));

        // Wait for shutdown in background
        _shutdownTask = Task.Run(async () =>
        {
            try
            {
                await app.WaitForShutdownAsync(_cts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Debug($"Management server error: {ex.Message}");
            }
        });

        _app = app;
        Log.Debug($"Management server started on http://localhost:{ManagementSetting.Port}");
    }

    public async Task StopAsync()
    {
        if (_app != null && _cts != null)
        {
            _cts.Cancel();
            try { await _app.StopAsync(); } catch { }
            try
            {
                if (_shutdownTask != null)
                    await _shutdownTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch { }
        }
        _cts?.Dispose();
        _cts = null;
        _app?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        _app = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Dispose();
        _app?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
    }
}