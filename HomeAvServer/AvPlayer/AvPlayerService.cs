using Managers.Helper;
using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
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

    public AvPlayerService()
    {
        _scanner = new VideoScanner();
        CurrentScanner = _scanner;
    }

    public async Task StartAsync()
    {
        _cts = new CancellationTokenSource();

        // VideoDirectories 已在启动时由 DriveConfigStore.Load() 派生（drives-config.json 的 drive × folder）。

        // ── Initial scan ──
        Log.Debug("AvPlayer: Starting initial scan...");
        try
        {
            // Try loading from cache first
            if (!_scanner.LoadFromCache())
            {
                _scanner.ScanAsync().GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"AvPlayer: Initial scan error: {ex.Message}");
        }

        var videos = _scanner.GetVideos();
        Log.Debug($"AvPlayer: {videos.Count} videos, {_scanner.GetFolders().Count} folders loaded");

        // ── Build ASP.NET Core app ──
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{AvPlayerSetting.Host}:{AvPlayerSetting.Port}");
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

        // Map API endpoints
        var api = new AvPlayerApi(_scanner);
        api.MapEndpoints(_app);

        // Map stream endpoint
        var streamer = new StreamHandler(_scanner);
        streamer.MapStreamEndpoint(_app);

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
        if (AvPlayerSetting.ScanIntervalSeconds > 0)
        {
            _scanTimer = new System.Threading.Timer(async _ =>
            {
                // 防止上一次扫描尚未完成时再次触发（大库 + 慢盘时扫描可能超过间隔），
                // 重叠扫描会占满线程池与磁盘 IO，拖慢整个程序（含 UI 线程的 await 续体）。
                if (Interlocked.Exchange(ref _scanRunning, 1) == 1)
                {
                    return;
                }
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
        _scanTimer?.Dispose();
        _scanTimer = null;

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
        _scanTimer?.Dispose();
        _cts?.Dispose();
        _app?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
    }
}