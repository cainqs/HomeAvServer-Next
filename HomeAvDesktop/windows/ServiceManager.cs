using System.Diagnostics;
using System.Net.Http;

namespace HomeAvDesktop;

/// <summary>
/// 启动/停止 HomeAvServerLauncher（server 模式）。通过 stdin 写入 quit 优雅停机；
/// 超时后 Kill 整个进程树，避免 PostgreSQL/Redis/引擎成为孤儿进程。
/// </summary>
public sealed class ServiceManager : IDisposable
{
    private readonly DesktopConfigStore _store;
    private readonly object _lock = new();
    private Process _process;
    private StreamWriter _stdin;
    private FileStream _logStream;
    private StreamWriter _logWriter;

    public ServiceManager(DesktopConfigStore store) => _store = store;

    public bool IsRunning { get { lock (_lock) return _process is { HasExited: false }; } }

    public int? Pid { get { lock (_lock) return _process is { HasExited: false } ? _process.Id : null; } }

    private static bool IsExecutable(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (Directory.Exists(path)) return false;
        // Windows 下 File.Exists 足够；在 macOS/Linux 上交叉构建时仅用于编译期，不实际运行
        return File.Exists(path);
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Path.Combine(dir.Trim(), name);
            if (File.Exists(p)) return p;
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var pe = p + ".exe";
                if (File.Exists(pe)) return pe;
            }
        }
        return null;
    }

    private static string? ResolveDotnet()
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_DOTNET");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Path.Combine(home, ".dotnet", "dotnet.exe");
        if (File.Exists(local)) return local;
        return FindOnPath("dotnet");
    }

    public (string Exe, List<string> Prefix, string Display)? ResolveLauncher()
    {
        var candidates = new List<string>();
        var env = Environment.GetEnvironmentVariable("HOMEAV_LAUNCHER");
        if (!string.IsNullOrWhiteSpace(env))
        {
            var p = Path.GetFullPath(env.Trim());
            if (Directory.Exists(p)) p = Path.Combine(p, "HomeAvServerLauncher.exe");
            candidates.Add(p);
        }
        var baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "HomeAvServerLauncher.exe"));
        candidates.Add(Path.Combine(baseDir, "launcher", "HomeAvServerLauncher.exe"));
        candidates.Add(Path.Combine(baseDir, "HomeAvServerLauncher.dll"));
        var parent = Directory.GetParent(baseDir)?.FullName;
        if (!string.IsNullOrEmpty(parent))
        {
            candidates.Add(Path.Combine(parent, "HomeAvServerLauncher.exe"));
            candidates.Add(Path.Combine(parent, "launcher", "HomeAvServerLauncher.exe"));
        }
        var repo = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", ".."));
        foreach (var rid in new[] { "win-x64", "win-arm64" })
        {
            candidates.Add(Path.Combine(repo, "publish", "launcher-" + rid, "HomeAvServerLauncher.exe"));
        }
        candidates.Add(Path.Combine(repo, "HomeAvServerLauncher", "bin", "Debug", "net10.0", "HomeAvServerLauncher.exe"));
        candidates.Add(Path.Combine(repo, "HomeAvServerLauncher", "bin", "Release", "net10.0", "HomeAvServerLauncher.exe"));

        foreach (var c in candidates.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            if (c.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(c))
                {
                    var dotnet = ResolveDotnet();
                    if (dotnet != null) return (dotnet, new List<string> { c }, c);
                }
            }
            else if (File.Exists(c))
            {
                return (c, new List<string>(), c);
            }
        }
        var onPath = FindOnPath("HomeAvServerLauncher");
        if (onPath != null) return (onPath, new List<string>(), onPath);
        return null;
    }

    private void OpenLog()
    {
        try
        {
            Directory.CreateDirectory(_store.LogsDir);
            var path = Path.Combine(_store.LogsDir, "desktop-service.log");
            _logStream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _logWriter = new StreamWriter(_logStream) { AutoFlush = true };
        }
        catch { }
    }

    private void AppendLog(string tag, string? line)
    {
        if (line == null || _logWriter == null) return;
        try { lock (_logWriter) _logWriter.WriteLine($"[{DateTime.Now:HH:mm:ss}] [{tag}] {line}"); } catch { }
    }

    public string Start()
    {
        if (IsRunning) return null;
        var resolved = ResolveLauncher();
        if (resolved == null)
            return "未找到 HomeAvServerLauncher.exe。请把它放到应用同目录（或 launcher 子目录），或设置环境变量 HOMEAV_LAUNCHER。";
        try { Directory.CreateDirectory(_store.LogsDir); } catch { }
        OpenLog();
        var psi = new ProcessStartInfo
        {
            FileName = resolved.Value.Exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(resolved.Value.Exe) ?? AppContext.BaseDirectory
        };
        foreach (var a in resolved.Value.Prefix) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--mode");
        psi.ArgumentList.Add("server");
        psi.ArgumentList.Add("--no-open");
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(_store.DataDir);
        try
        {
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) => AppendLog("out", e.Data);
            p.ErrorDataReceived += (_, e) => AppendLog("err", e.Data);
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            lock (_lock)
            {
                _process = p;
                _stdin = p.StandardInput;
            }
            return null;
        }
        catch (Exception ex)
        {
            try { _logWriter?.Dispose(); } catch { }
            _logWriter = null;
            return $"启动 HomeAvServerLauncher 失败：{ex.Message}";
        }
    }

    /// <summary>优雅停止：先写 quit 到 stdin，超时再 Kill 整个进程树。返回 Task 在线程池完成。</summary>
    public Task StopAsync()
    {
        return Task.Run(() =>
        {
            Process p;
            StreamWriter stdin;
            lock (_lock)
            {
                p = _process;
                stdin = _stdin;
            }
            if (p != null)
            {
                try
                {
                    if (!p.HasExited && stdin != null)
                    {
                        stdin.WriteLine("quit");
                        stdin.Flush();
                        try { stdin.Close(); } catch { }
                    }
                }
                catch { }
                try
                {
                    if (!p.WaitForExit(9000))
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(5000);
                    }
                }
                catch { }
            }
            lock (_lock)
            {
                try { _process?.Dispose(); } catch { }
                _process = null;
                _stdin = null;
                try { _logWriter?.Dispose(); } catch { }
                _logWriter = null;
                _logStream = null;
            }
        });
    }

    public void StopSync()
    {
        try { StopAsync().Wait(TimeSpan.FromSeconds(18)); } catch { }
    }

    public static bool HttpReachable(string url, int timeoutMs = 1500)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = true };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
            using var resp = client.GetAsync(url).GetAwaiter().GetResult();
            var code = (int)resp.StatusCode;
            return code > 0 && code < 500;
        }
        catch { return false; }
    }

    public static bool WaitForPortal(string url, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (HttpReachable(url, 1200)) return true;
            Thread.Sleep(600);
        }
        return false;
    }

    public void Dispose()
    {
        if (IsRunning) StopSync();
        else
        {
            try { _logWriter?.Dispose(); } catch { }
        }
    }
}
