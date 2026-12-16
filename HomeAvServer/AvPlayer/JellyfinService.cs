using System.Net;
using System.Net.Sockets;
using Managers.Helper;
using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// Jellyfin 兼容 API 服务（独立 Kestrel 端口，默认 3400）。供 Infuse 以 Jellyfin/Emby 源接入。
/// 仅当 JellyfinSetting.Enabled 时启动；未配账号密码则拒绝启动。
/// 启动顺序要求放在 Management/AvPlayer 之后（依赖 JavLibraryServices.Database 与 CurrentScanner）。
/// </summary>
public sealed class JellyfinService : IDisposable
{
    private WebApplication? _app;
    private Task? _serverTask;
    private CancellationTokenSource? _cts;
    private System.Threading.Timer? _timer;
    private DateTime _metadataLoadedAt;
    private bool _disposed;

    public async Task StartAsync()
    {
        if (!JellyfinSetting.Enabled)
        {
            Log.Debug("Jellyfin: 未启用（Jellyfin:Enabled=false），跳过");
            return;
        }

        JellyfinAuth.Initialize(); // 未配凭据会抛错，宿主捕获后不启动

        _cts = new CancellationTokenSource();

        // 先用扫描器缓存快速建一份（不查 DB，秒级），保证客户端启动后马上能建索引；DB 元数据随后后台补。
        try
        {
            await JellyfinCatalog.BuildAsync(reloadMetadata: false, _cts.Token);
        }
        catch (Exception ex)
        {
            Log.Debug($"Jellyfin: 初次 catalog 构建失败（将后台重试）: {ex.Message}");
        }

        // 后台补全元数据（DB 可用时）：重建一次带元数据的 catalog；失败不影响已可用的版本。
        var metaCts = _cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), metaCts.Token);
                await JellyfinCatalog.BuildAsync(reloadMetadata: true, metaCts.Token);
                _metadataLoadedAt = DateTime.UtcNow;
            }
            catch { }
        });

        _metadataLoadedAt = DateTime.UtcNow;
        var snap = JellyfinCatalog.Current;
        Log.Debug($"Jellyfin: catalog 就绪 - 视频 {snap?.AllMovies.Count ?? 0}，文件夹 {snap?.Folders.Count ?? 0}");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{JellyfinSetting.Host}:{JellyfinSetting.Port}");
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Limits.MaxRequestBodySize = 4 * 1024 * 1024;
            o.AddServerHeader = false;
        });

        _app = builder.Build();
        var api = new JellyfinApi();
        ((IApplicationBuilder)_app).Run(api.HandleAsync);

        _app.StartAsync(_cts.Token).GetAwaiter().GetResult();
        _serverTask = Task.Run(async () =>
        {
            try { await _app.WaitForShutdownAsync(_cts.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Debug($"Jellyfin server error: {ex.Message}"); }
        });

        // 初次 catalog 为空（DB/扫描器刚就绪等）：后台每 10 秒重试，尽快补全，避免客户端长时间看到空库。
        var retryCts = _cts;
        if ((JellyfinCatalog.Current?.AllMovies.Count ?? 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 12 && !retryCts.IsCancellationRequested; i++)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(10), retryCts.Token); }
                    catch { break; }
                    try { await JellyfinCatalog.BuildAsync(reloadMetadata: false, retryCts.Token); } catch { }
                    if ((JellyfinCatalog.Current?.AllMovies.Count ?? 0) > 0) break;
                }
            });
        }

        // 定期重扫文件（复用 scanner 缓存），元数据按需重载
        if (JellyfinSetting.ScanIntervalSeconds > 0)
        {
            _timer = new System.Threading.Timer(async _ =>
            {
                try
                {
                    var reloadMeta = JellyfinSetting.MetadataRefreshMinutes > 0
                        && DateTime.UtcNow - _metadataLoadedAt >= TimeSpan.FromMinutes(JellyfinSetting.MetadataRefreshMinutes);
                    await JellyfinCatalog.BuildAsync(reloadMeta, _cts.Token);
                    if (reloadMeta) _metadataLoadedAt = DateTime.UtcNow;
                }
                catch (Exception ex) { Log.Debug($"Jellyfin catalog refresh error: {ex.Message}"); }
            }, null, JellyfinSetting.ScanIntervalSeconds * 1000, JellyfinSetting.ScanIntervalSeconds * 1000);
        }

        Log.Debug($"Jellyfin server started on http://localhost:{JellyfinSetting.Port}（仅局域网，用户名密码认证）");
        foreach (var ip in GetLocalIPs())
            Log.Debug($"Jellyfin: http://{ip}:{JellyfinSetting.Port}/");
    }

    /// <summary>当前运行的 Jellyfin 服务实例（配置变更后可热重启）。</summary>
    public static JellyfinService? Current { get; set; }

    /// <summary>配置页修改 Jellyfin 后热重启：先停、再按新设置启动（禁用则只停）。</summary>
    public async Task RestartAsync()
    {
        try { await StopAsync(); } catch { }
        try { await StartAsync(); }
        catch (Exception ex) { Log.Debug($"Jellyfin restart error: {ex.Message}"); }
    }

    public async Task StopAsync()
    {
        _timer?.Dispose();
        _timer = null;
        if (_app != null && _cts != null)
        {
            _cts.Cancel();
            try { await _app.StopAsync(); } catch { }
            try { if (_serverTask != null) await _serverTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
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
            foreach (var a in Dns.GetHostAddresses(Dns.GetHostName()))
                if (a.AddressFamily == AddressFamily.InterNetwork) ips.Add(a.ToString());
        }
        catch { }
        return ips;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Dispose();
        _cts?.Dispose();
        _app?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
    }
}