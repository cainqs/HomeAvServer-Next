using JavLibraryCrawler;
using JavLibraryCrawler.Services;
using Managers.Helper;
using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace HomeAvServer.AvPlayer;

public class ManagementService : IDisposable
{
    private WebApplication? _app;
    private Task? _shutdownTask;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public async Task StartAsync()
    {
        _cts = new CancellationTokenSource();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{ManagementSetting.Host}:{ManagementSetting.Port}");

        // 注册 javlibrary 全部服务（API + 网页 + 后台定时任务）
        builder.Services.AddJavLibrary();
        // 115 网盘 AV 扫描器（供 AvFileSyncService 写入 Redis avfiles 索引）
        builder.Services.AddSingleton<ICloudAvScanner, D115AvScanner>();

        var app = builder.Build();

        // 条件鉴权：部署配置了 AvPlayer:AuthToken（非空）时保护所有 /api/*，未配置则不拦截。
        // 必须放在 MapJavLibraryEndpoints / MapEndpoints 之前，中间件才能排在路由映射前面。
        app.Use(ManagementAuthMiddleware.Create());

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

        // Also serve AvPlayer UI at /avplayer
        var avplayerPath = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (Directory.Exists(avplayerPath))
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(avplayerPath),
                RequestPath = "/avplayer",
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

        // 挂载 javlibrary 中间件与路由（/api/* + /crawler 网页 + Swagger）
        app.MapJavLibraryEndpoints();

        // Map management API
        var api = new ManagementApi();
        api.MapEndpoints(app);

        // SPA fallback: serve manage/index.html
        app.MapGet("/", () =>
        {
            var indexPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "manage", "index.html");
            if (File.Exists(indexPath))
            {
                return Results.File(indexPath, "text/html; charset=utf-8");
            }
            return Results.Text("Management UI not found", statusCode: 404);
        });

        // SPA fallback for client-side routing (React BrowserRouter deep links, e.g. /db)
        app.MapFallback(() =>
        {
            var indexPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "manage", "index.html");
            if (File.Exists(indexPath))
            {
                return Results.File(indexPath, "text/html; charset=utf-8");
            }
            return Results.Text("Management UI not found", statusCode: 404);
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