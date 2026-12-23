using Managers.Helper;
using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;

namespace HomeAvServer.AvPlayer;

public class AvPlayerService : IDisposable
{
    private WebApplication? _app;
    private Task? _serverTask;
    private CancellationTokenSource? _cts;
    private System.Threading.Timer? _scanTimer;
    private readonly VideoScanner _scanner;
    private bool _disposed;
    private int _scanRunning;

    public static VideoScanner? CurrentScanner { get; private set; }
    public VideoScanner Scanner => _scanner;

    public AvPlayerService()
    {
        _scanner = new VideoScanner();
        CurrentScanner = _scanner;
    }

    /// <summary>初始化扫描器（读取缓存或首次扫描）。统一端口模式下由宿主在合并 Web 服务启动前调用。</summary>
    public async Task InitializeScannerAsync()
    {
        // VideoDirectories 已在启动时由 DriveConfigStore.Load() 派生（drives-config.json 的 drive × folder）。
        Log.Debug("AvPlayer: Starting initial scan...");
        try
        {
            if (!_scanner.LoadFromCache())
            {
                await _scanner.ScanAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"AvPlayer: Initial scan error: {ex.Message}");
        }
        var videos = _scanner.GetVideos();
        Log.Debug($"AvPlayer: {videos.Count} videos, {_scanner.GetFolders().Count} folders loaded");
    }

    /// <summary>把 AvPlayer 的 API 与 /stream/{id} 映射到已有 WebApplication（prefix 如 "/av"）。</summary>
    public void MapEndpoints(WebApplication app, string prefix = "")
    {
        var api = new AvPlayerApi(_scanner);
        api.MapEndpoints(app, prefix);
        var streamer = new StreamHandler(_scanner);
        streamer.MapStreamEndpoint(app, prefix);
    }

    /// <summary>启动周期扫描定时器。</summary>
    public void StartScanTimer()
    {
        if (AvPlayerSetting.ScanIntervalSeconds <= 0) return;
        _scanTimer = new System.Threading.Timer(async _ =>
        {
            if (Interlocked.Exchange(ref _scanRunning, 1) == 1) return;
            try
            {
                await _scanner.ScanAsync();
                var v = _scanner.GetVideos();
                Log.Debug($"AvPlayer auto-refresh: {v.Count} videos");
            }
            catch (Exception ex)
            {
                Log.Debug($"AvPlayer scan timer error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _scanRunning, 0);
            }
        }, null, AvPlayerSetting.ScanIntervalSeconds * 1000, AvPlayerSetting.ScanIntervalSeconds * 1000);
    }

    public void StopScanTimer()
    {
        _scanTimer?.Dispose();
        _scanTimer = null;
    }

    public async Task StartAsync()
    {
        _cts = new CancellationTokenSource();

        await InitializeScannerAsync();

        // ── Build ASP.NET Core app ──
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{AvPlayerSetting.Host}:{AvPlayerSetting.Port}");
        // 降低日志体积：框架请求日志降为 Warning，Kestrel 断开警告降为 Error。
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Error);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = null;
            options.Limits.MaxRequestBufferSize = 1024 * 1024;
        });

        // Add CORS services
        builder.Services.AddCors();

        _app = builder.Build();

        // CORS
        _app.UseCors(policy =>
        {
            policy.AllowAnyOrigin()
                  .AllowAnyMethod()
                  .AllowAnyHeader()
                  .WithExposedHeaders("Content-Range", "Accept-Ranges", "Content-Length");
        });

        // Static files (Web UI) - wwwroot
        var wwwrootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (Directory.Exists(wwwrootPath))
        {
            _app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(wwwrootPath),
                ServeUnknownFileTypes = false
            });
        }

        // Map API endpoints + stream endpoint
        MapEndpoints(_app);

        // SPA fallback: serve index.html for root
        _app.MapGet("/", () =>
        {
            var indexPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html");
            if (File.Exists(indexPath))
            {
                return Results.File(indexPath, "text/html; charset=utf-8");
            }
            return Results.Text("AvPlayer Web UI not found", statusCode: 404);
        });

        // ── Start server (returns immediately after Kestrel starts listening) ──
        _app.StartAsync(_cts.Token).GetAwaiter().GetResult();

        // Run shutdown wait in background
        _serverTask = Task.Run(async () =>
        {
            try
            {
                await _app.WaitForShutdownAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
            catch (Exception ex)
            {
                Log.Debug($"AvPlayer server error: {ex.Message}");
            }
        });

        // ── Periodic scan ──
        StartScanTimer();

        // ── Log local IPs ──
        var port = AvPlayerSetting.Port;
        Log.Debug($"AvPlayer server started on http://localhost:{port}");
        foreach (var ip in GetLocalIPs())
        {
            Log.Debug($"AvPlayer: http://{ip}:{port}");
        }
    }

    public async Task StopAsync()
    {
        StopScanTimer();

        if (_app != null && _cts != null)
        {
            _cts.Cancel();
            try
            {
                await _app.StopAsync();
            }
            catch { }
            try
            {
                if (_serverTask != null)
                {
                    await _serverTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            catch { }
        }

        _cts?.Dispose();
        _cts = null;
        _app?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        _app = null;
    }

    private static List<string> GetLocalIPs()
    {
        var ips = new List<string>();
        try
        {
            var host = Dns.GetHostName();
            var addresses = Dns.GetHostAddresses(host);
            foreach (var addr in addresses)
            {
                if (addr.AddressFamily == AddressFamily.InterNetwork)
                {
                    ips.Add(addr.ToString());
                }
            }
        }
        catch { }
        return ips;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopScanTimer();
        _cts?.Dispose();
        _app?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
    }
}