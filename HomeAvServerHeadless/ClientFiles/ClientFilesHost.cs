using HomeAvServerHeadless.ClientFiles;
using Managers.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace HomeAvServerHeadless;

/// <summary>
/// 客户端本机文件服务（Headless 引擎的 --client-files 模式）：
/// 仅监听 127.0.0.1，由桌面壳/启动器在 client 模式下拉起；独立配置目录（不读写服务器配置）。
/// </summary>
internal static class ClientFilesHost
{
    private static readonly Dictionary<string, string> Args = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(string[] args)
    {
        ParseArgs(args);
        var dataDir = GetArg("--data-dir") ?? Environment.GetEnvironmentVariable("HOMEAV_DATA_DIR") ?? DefaultDataDir();
        dataDir = Path.GetFullPath(ExpandPath(dataDir));
        var configDir = GetArg("--config-dir");
        configDir = string.IsNullOrWhiteSpace(configDir)
            ? Path.Combine(dataDir, "client-config")
            : Path.GetFullPath(ExpandPath(configDir!));
        var port = int.TryParse(GetArg("--port"), out var p) && p > 0 ? p : 3210;
        var localToken = GetArg("--token") ?? Environment.GetEnvironmentVariable("HOMEAV_LOCAL_TOKEN") ?? "";
        if (string.IsNullOrWhiteSpace(localToken))
        {
            Console.Error.WriteLine("[client-files] 缺少本机访问令牌（--token）");
            return 2;
        }
        var serverUrl = (GetArg("--server-url") ?? "").Trim().TrimEnd('/');

        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(Path.Combine(dataDir, "thumbnails"));
        Directory.CreateDirectory(Path.Combine(dataDir, "merge"));
        Directory.CreateDirectory(Path.Combine(dataDir, "playlists"));

        Environment.SetEnvironmentVariable("HOMEAV_CONFIG_DIR", configDir);
        Environment.SetEnvironmentVariable("HOMEAV_DATA_DIR", dataDir);

        // 客户端本机配置：只读 client-config；无 appsettings 时使用默认值。
        AppConfig.Initialize(configDir);
        FolderSetting.ThumbnailLocation = Path.Combine(dataDir, "thumbnails");
        FolderSetting.MergeFile = Path.Combine(dataDir, "merge");
        FolderSetting.PotPlayerPlayListLocation = Path.Combine(dataDir, "playlists");
        FolderSetting.PlayerApp = OperatingSystem.IsWindows() ? "PotPlayer" : "IINA";
        FolderSetting.FfmpegLocation = FindFfmpeg();

        DriveConfigStore.LoadClient();
        ClientFilesConfigStore.Initialize(configDir);

        var opts = new ClientFilesRuntimeOptions
        {
            Port = port,
            LocalToken = localToken,
            ServerUrl = serverUrl,
            DataDir = dataDir,
            ConfigDir = configDir
        };
        var server = new ClientServerClient(serverUrl);
        var index = new LocalIndexService();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.WebHost.ConfigureKestrel(o => { o.Limits.MaxRequestBodySize = null; });
        // 降低日志体积：框架请求日志降为 Warning，Kestrel 断开警告降为 Error。
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Error);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        builder.Services.AddCors();
        var app = builder.Build();

        app.UseCors(policy =>
        {
            policy.AllowAnyOrigin()
                  .AllowAnyMethod()
                  .AllowAnyHeader()
                  .WithExposedHeaders("Content-Range", "Accept-Ranges", "Content-Length");
        });

        // 本机令牌校验：所有 /api/* 与 /thumbs/* 请求都需要 X-Local-Token 头或 ?localToken= 查询参数
        // （播放器的 m3u / 流地址靠查询参数携带；跨源网页无法在不知道令牌的情况下读写本机文件）。
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "/";
            var isApi = path.StartsWith("/api", StringComparison.OrdinalIgnoreCase) && (path.Length == 4 || path[4] == '/');
            var isThumbs = path.StartsWith("/thumbs", StringComparison.OrdinalIgnoreCase) && (path.Length == 7 || path[7] == '/');
            if (isApi || isThumbs)
            {
                var provided = ctx.Request.Headers["X-Local-Token"].ToString();
                if (string.IsNullOrEmpty(provided)) provided = ctx.Request.Query["localToken"].ToString();
                if (string.IsNullOrEmpty(provided))
                {
                    var auth = ctx.Request.Headers.Authorization.ToString();
                    if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                        provided = auth.Substring("Bearer ".Length).Trim();
                }
                if (!SafeEquals(provided, localToken))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    await ctx.Response.WriteAsJsonAsync(new { error = "本机文件服务未授权：缺少或错误的本机令牌" });
                    return;
                }
            }
            await next();
        });

        ClientFileApi.MapEndpoints(app, opts, server, index);

        await app.StartAsync();
        Console.WriteLine($"[client-files] 本机文件服务已启动: http://127.0.0.1:{port}  (服务器: {(serverUrl.Length > 0 ? serverUrl : "(未配置)")}, 配置目录: {configDir})");

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            tcs.TrySetResult();
        };
        using var sigTerm = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                tcs.TrySetResult();
            });

        await tcs.Task;
        Console.WriteLine("[client-files] 正在关闭本机文件服务…");
        try
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(stopCts.Token);
        }
        catch { }
        return 0;
    }

    private static void ParseArgs(string[] args)
    {
        Args.Clear();
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--")) continue;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
            {
                Args[a] = args[++i];
            }
            else
            {
                Args[a] = "1";
            }
        }
    }

    private static string? GetArg(string name) => Args.TryGetValue(name, out var v) ? v : null;

    private static string ExpandPath(string path)
    {
        path = path.Trim();
        if (path == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/") || path.StartsWith("~\\"))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        return path;
    }

    private static string DefaultDataDir()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeAvServer");
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "HomeAvServer");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "HomeAvServer");
    }

    private static string FindFfmpeg()
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_FFMPEG");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), exe);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        foreach (var p in new[]
                 {
                     "/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg",
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "bin", exe)
                 })
        {
            if (File.Exists(p)) return p;
        }
        return "";
    }

    private static bool SafeEquals(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a.Length != b.Length) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }
}
