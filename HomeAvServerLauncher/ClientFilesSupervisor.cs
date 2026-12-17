using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HomeAvServerLauncher;

/// <summary>
/// 客户端模式监督器：拉起 Headless 引擎的 --client-files 本机文件服务（仅监听 127.0.0.1），
/// 把 {port, token, serverUrl, pid} 写入 &lt;dataDir&gt;/client-files-runtime.json 供桌面壳读取，
/// 并在退出时优雅停止子进程。不启动 PostgreSQL / Redis / Bark / 门户。
/// </summary>
public sealed class ClientFilesSupervisor
{
    private readonly LauncherConfig _config;
    private readonly string _dataDir;
    private readonly string _configDir;
    private readonly string _logsDir;
    private Process? _engine;

    public ClientFilesSupervisor(LauncherConfig config, string dataDir)
    {
        _config = config;
        _dataDir = dataDir;
        _configDir = Path.Combine(dataDir, "client-config");
        _logsDir = Path.Combine(dataDir, "logs");
    }

    private static string RuntimePath(string dataDir) => Path.Combine(dataDir, "client-files-runtime.json");

    public async Task<int> RunAsync(string serverUrl)
    {
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_configDir);
        Directory.CreateDirectory(_logsDir);
        LauncherLog.Initialize(_logsDir);
        LauncherLog.Info($"HomeAvServer 启动器（client 模式），数据目录：{_dataDir}，服务器：{serverUrl}");

        var runtimePath = RuntimePath(_dataDir);
        try { if (File.Exists(runtimePath)) File.Delete(runtimePath); } catch { }

        var engine = ResolveEnginePath();
        if (engine == null)
        {
            LauncherLog.Warn("未找到 HomeAvServerHeadless 引擎，跳过本机文件服务（仅打开远端门户）。请把引擎放到安装目录 engine/ 或设置 HOMEAV_ENGINE。");
            if (_config.OpenBrowser) ProcessHelpers.OpenBrowser(serverUrl);
            return 0;
        }

        string exe;
        var args = new List<string>();
        if (engine.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var dotnet = ResolveDotnet();
            if (dotnet == null)
            {
                LauncherLog.Error("引擎是 .dll，但未找到 dotnet 运行时（可设置 HOMEAV_DOTNET）。");
                return 1;
            }
            exe = dotnet;
            args.Add(engine);
        }
        else
        {
            exe = engine;
        }

        var port = PickFreePort();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        args.AddRange(new[]
        {
            "--client-files",
            "--port", port.ToString(),
            "--token", token,
            "--server-url", serverUrl,
            "--data-dir", _dataDir,
            "--config-dir", _configDir
        });

        var env = new Dictionary<string, string>
        {
            ["HOMEAV_CONFIG_DIR"] = _configDir,
            ["HOMEAV_DATA_DIR"] = _dataDir,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["ASPNETCORE_ENVIRONMENT"] = "Production"
        };
        var workDir = Path.GetDirectoryName(engine)!;
        _engine = ProcessHelpers.StartLogged("client-files", exe, args, env, workDir, Path.Combine(_logsDir, "client-files.log"));
        WriteRuntime(runtimePath, port, token, serverUrl, _engine.Id);
        LauncherLog.Info($"正在启动本机文件服务（端口 {port}）…");

        using var exitCts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            LauncherLog.Info("收到退出信号，正在停止本机文件服务…");
            exitCts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        using var sigTerm = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                LauncherLog.Info("收到 SIGTERM，正在停止本机文件服务…");
                exitCts.Cancel();
            });

        _ = Task.Run(async () =>
        {
            try
            {
                while (!exitCts.IsCancellationRequested)
                {
                    var line = await Console.In.ReadLineAsync();
                    if (line == null)
                    {
                        // 桌面壳退出/管道关闭：优雅停止子进程
                        LauncherLog.Info("stdin 已关闭（父进程退出），正在停止本机文件服务…");
                        exitCts.Cancel();
                        break;
                    }
                    var cmd = line.Trim().ToLowerInvariant();
                    if (cmd == "quit" || cmd == "stop" || cmd == "exit")
                    {
                        LauncherLog.Info("收到 quit 指令，正在停止本机文件服务…");
                        exitCts.Cancel();
                        break;
                    }
                }
            }
            catch { }
        });

        try
        {
            var ready = await WaitReadyAsync(port, token, TimeSpan.FromSeconds(30), _engine);
            if (!ready)
            {
                LauncherLog.Error($"本机文件服务启动失败或超时（http://127.0.0.1:{port}）。{ReadLogTail(Path.Combine(_logsDir, "client-files.log"))}");
                return 1;
            }
            LauncherLog.Info($"本机文件服务已就绪：http://127.0.0.1:{port}");
            if (_config.OpenBrowser) ProcessHelpers.OpenBrowser(serverUrl);

            while (!exitCts.IsCancellationRequested)
            {
                if (_engine != null && _engine.HasExited)
                {
                    LauncherLog.Error($"本机文件服务进程已退出（exit code {_engine.ExitCode}）");
                    return 1;
                }
                await Task.Delay(500);
            }
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            sigTerm?.Dispose();
            if (_engine != null)
            {
                LauncherLog.Info("停止本机文件服务…");
                await ProcessHelpers.StopProcessAsync(_engine, 10_000);
                _engine = null;
            }
            try { if (File.Exists(runtimePath)) File.Delete(runtimePath); } catch { }
            LauncherLog.Info("客户端已停止");
        }
    }

    private static void WriteRuntime(string path, int port, string token, string serverUrl, int pid)
    {
        var payload = JsonSerializer.Serialize(new
        {
            port,
            token,
            serverUrl,
            pid,
            startedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
        }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, payload + Environment.NewLine, new UTF8Encoding(false));
    }

    private static int PickFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<bool> WaitReadyAsync(int port, string token, TimeSpan timeout, Process? watch)
    {
        var url = $"http://127.0.0.1:{port}/api/local/health";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (watch != null && watch.HasExited) return false;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("X-Local-Token", token);
                using var resp = await http.SendAsync(req);
                if (resp.IsSuccessStatusCode) return true;
            }
            catch { }
            await Task.Delay(300);
        }
        return false;
    }

    private string? ResolveEnginePath()
    {
        var candidates = new List<string>();
        void AddCandidate(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            p = p.Trim();
            if (p.StartsWith("~/"))
                p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), p[2..]);
            if (Directory.Exists(p))
            {
                var names = OperatingSystem.IsWindows()
                    ? new[] { "HomeAvServerHeadless.exe", "HomeAvServerHeadless.dll" }
                    : new[] { "HomeAvServerHeadless", "HomeAvServerHeadless.dll" };
                foreach (var n in names) candidates.Add(Path.Combine(p, n));
            }
            else
            {
                candidates.Add(p);
            }
        }

        AddCandidate(_config.EnginePath);
        AddCandidate(Environment.GetEnvironmentVariable("HOMEAV_ENGINE"));

        var launcherDir = AppContext.BaseDirectory;
        var engineNames = OperatingSystem.IsWindows()
            ? new[] { "HomeAvServerHeadless.exe", "HomeAvServerHeadless.dll" }
            : new[] { "HomeAvServerHeadless", "HomeAvServerHeadless.dll" };
        foreach (var baseDir in new[]
                 {
                     Path.Combine(launcherDir, "engine"),
                     launcherDir,
                     Path.Combine(launcherDir, "..", "engine"),
                     Path.GetFullPath(Path.Combine(launcherDir, "..", "..", "..", "publish", "osx-arm64")),
                     Path.GetFullPath(Path.Combine(launcherDir, "..", "..", "..", "publish", "win-x64")),
                     Path.GetFullPath(Path.Combine(launcherDir, "..", "..", "..", "HomeAvServerHeadless", "bin", "Release", "net10.0")),
                     Path.GetFullPath(Path.Combine(launcherDir, "..", "..", "..", "HomeAvServerHeadless", "bin", "Debug", "net10.0"))
                 })
        {
            foreach (var n in engineNames) candidates.Add(Path.Combine(baseDir, n));
        }

        foreach (var c in candidates.Distinct())
        {
            if (File.Exists(c)) return Path.GetFullPath(c);
        }
        return null;
    }

    private static string? ResolveDotnet()
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_DOTNET");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var homeDotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (File.Exists(homeDotnet)) return homeDotnet;
        return ProcessHelpers.FindOnPath("dotnet");
    }

    private static string ReadLogTail(string logPath)
    {
        try
        {
            if (!File.Exists(logPath)) return "";
            var lines = File.ReadLines(logPath).TakeLast(8).ToList();
            return lines.Count == 0 ? "" : "\n" + string.Join("\n", lines);
        }
        catch { return ""; }
    }
}
