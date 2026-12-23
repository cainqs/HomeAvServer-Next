using System.Collections.Concurrent;
using System.IO.Compression;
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

namespace HomeAvServerHeadless;

/// <summary>
/// 3000 统一入口：托管三系统统一 React 前端（wwwroot/portal），
/// 并把 /api/*、/thumbs/*、/swagger 反向代理到 Management（3200）。
/// AvPlayer（3100）不代理——前端按同主机 3100 直连（CORS 已放开）。
/// </summary>
public class PortalService : IDisposable
{
    private WebApplication? _app;
    private Task? _shutdownTask;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    private readonly HttpClient _http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = System.Net.DecompressionMethods.None,
    })
    {
        // 后端 playtab/load / global-scan 冷缓存时可超过 100s；给 10 分钟上限避免永久挂起。
        Timeout = TimeSpan.FromMinutes(10),
    };

    // 在线用户跟踪：记录每个客户端 IP 最近一次请求时间。
    private readonly ConcurrentDictionary<string, DateTime> _lastSeen = new(StringComparer.Ordinal);
    private static readonly TimeSpan ActiveWindow = TimeSpan.FromMinutes(5);

    public async Task StartAsync()
    {
        _cts = new CancellationTokenSource();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{PortalSetting.Host}:{PortalSetting.Port}");
        // 降低日志体积：框架请求日志降为 Warning，Kestrel 断开警告降为 Error。
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Error);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = null;
        });
        // 响应压缩：手机经 Tailscale / 慢网络访问时，门户 JS/CSS/JSON 体积可缩小约 3–5 倍。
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

        var upstream = $"http://127.0.0.1:{ManagementSetting.Port}";

        // ── 在线用户跟踪 + /api/dashboard/connections ──
        // 必须在代理中间件之前注册，否则 /api/dashboard/connections 会被转发到 3200。
        app.Use(async (ctx, next) =>
        {
            var ip = ctx.Connection.RemoteIpAddress?.ToString();
            if (!string.IsNullOrEmpty(ip))
            {
                _lastSeen[ip] = DateTime.UtcNow;
            }

            var path = ctx.Request.Path.Value ?? "/";
            if (path.Equals("/api/dashboard/connections", StringComparison.OrdinalIgnoreCase))
            {
                var cutoff = DateTime.UtcNow - ActiveWindow;
                foreach (var kv in _lastSeen)
                {
                    if (kv.Value < cutoff) _lastSeen.TryRemove(kv.Key, out _);
                }
                var active = _lastSeen.Where(kv => kv.Value >= cutoff)
                                     .Select(kv => kv.Key)
                                     .OrderBy(x => x)
                                     .ToList();

                await ctx.Response.WriteAsJsonAsync(new
                {
                    activeConnections = active.Count,
                    clients = active,
                    windowSeconds = (int)ActiveWindow.TotalSeconds
                }, _cts.Token);
                return;
            }

            await next();
        });

        // ── 反向代理：/api/*、/thumbs/*、/swagger → 3200 ──
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "/";
            if (path.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/thumbs", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase))
            {
                await ProxyAsync(ctx, upstream, _cts.Token);
                return;
            }
            await next();
        });

        // ── 统一前端静态资源（SPA）──
        var portalRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot", "portal");
        if (Directory.Exists(portalRoot))
        {
            app.UseDefaultFiles();
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(portalRoot),
                // index.html 每次部署都会换 hash，禁止缓存；hashed assets 内容寻址，可永久缓存
                OnPrepareResponse = staticCtx =>
                {
                    var path = staticCtx.Context.Request.Path.Value ?? "";
                    if (path.EndsWith("index.html", StringComparison.OrdinalIgnoreCase) || path == "/")
                    {
                        staticCtx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                    }
                    else if (path.Contains("/assets/", StringComparison.OrdinalIgnoreCase))
                    {
                        staticCtx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                    }
                },
            });

            // SPA fallback：/avplayer、/crawler/* 等深链接回退到 index.html
            app.MapFallback(async ctx =>
            {
                var indexPath = Path.Combine(portalRoot, "index.html");
                if (File.Exists(indexPath))
                {
                    var bytes = await File.ReadAllBytesAsync(indexPath, _cts.Token);
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    ctx.Response.ContentLength = bytes.Length;
                    ctx.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                    await ctx.Response.Body.WriteAsync(bytes, _cts.Token);
                }
                else
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    await ctx.Response.WriteAsync("Portal UI not found", _cts.Token);
                }
            });
        }
        else
        {
            app.MapGet("/", () => Results.Text("Portal UI not found (wwwroot/portal missing)", statusCode: StatusCodes.Status404NotFound));
        }

        app.StartAsync(_cts.Token).GetAwaiter().GetResult();

        _shutdownTask = Task.Run(async () =>
        {
            try
            {
                await app.WaitForShutdownAsync(_cts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Debug($"Portal server error: {ex.Message}");
            }
        });

        _app = app;
        Log.Debug($"Portal server started on http://localhost:{PortalSetting.Port}");
    }

    private async Task ProxyAsync(HttpContext ctx, string upstream, CancellationToken ct)
    {
        var req = ctx.Request;
        var target = upstream + req.Path + req.QueryString;

        using var upstreamReq = new HttpRequestMessage(new HttpMethod(req.Method), target);

        // 请求体（POST/PUT/PATCH）
        // 注意：MemoryStream 不能在 SendAsync 之前释放——StreamContent 会在发送时才读取它，
        // 若用 using 提前 Dispose，HttpClient 会抛 "Error while copying content to a stream"（表现为 502）。
        if (HttpMethods.IsPost(req.Method) || HttpMethods.IsPut(req.Method) || HttpMethods.IsPatch(req.Method))
        {
            var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms, ct);
            ms.Position = 0;
            upstreamReq.Content = new StreamContent(ms);
            if (!string.IsNullOrEmpty(req.ContentType))
            {
                upstreamReq.Content.Headers.TryAddWithoutValidation("Content-Type", req.ContentType);
            }
        }

        // 请求头（跳过会破坏转发的头）。
        // Host 必须转发原始值：上游（3200）据此构造绝对地址（如 /api/playtab/playlist 生成的
        // m3u 流地址、重定向等）。HttpClient 的 Host 头要走专用属性，不能 TryAddWithoutValidation。
        if (!string.IsNullOrEmpty(req.Host.Value))
        {
            upstreamReq.Headers.Host = req.Host.Value;
        }
        foreach (var header in req.Headers)
        {
            if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                continue;
            upstreamReq.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }

        try
        {
            using var upstreamRes = await _http.SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, ct);

            ctx.Response.StatusCode = (int)upstreamRes.StatusCode;

            // 响应头
            foreach (var header in upstreamRes.Headers)
            {
                if (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                ctx.Response.Headers[header.Key] = header.Value.ToArray();
            }
            foreach (var header in upstreamRes.Content.Headers)
            {
                if (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.ContentType = string.Join(", ", header.Value);
                    continue;
                }
                ctx.Response.Headers[header.Key] = header.Value.ToArray();
            }

            await upstreamRes.Content.CopyToAsync(ctx.Response.Body, ct);
        }
        catch (HttpRequestException ex)
        {
            if (!ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
                await ctx.Response.WriteAsync($"Upstream unreachable: {ex.Message}", ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 关停时正常中断
        }
        catch (OperationCanceledException)
        {
            // 上游 HttpClient 超时（10 分钟）；返回 504 而不是让 Kestrel 兜底成 500。
            if (!ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                await ctx.Response.WriteAsync("Upstream timeout", ct);
            }
        }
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
        _http.Dispose();
        _app?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
    }
}
