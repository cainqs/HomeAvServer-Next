using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace HomeAvServerLauncher;

public static class ProcessHelpers
{
    private static string ExeName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    public static string? FindInDir(string? dir, string name)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
        var p = Path.Combine(dir, ExeName(name));
        if (File.Exists(p)) return p;
        // 某些 Windows 发行包可执行文件不带 .exe 查找
        var raw = Path.Combine(dir, name);
        return File.Exists(raw) ? raw : null;
    }

    public static string? FindOnPath(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = FindInDir(dir.Trim(), name);
            if (p != null) return p;
        }
        return null;
    }

    /// <summary>按 配置目录 → 环境变量 → 安装目录候选子目录 → PATH 的顺序查找包含指定可执行文件的 bin 目录。</summary>
    public static string? ResolveBinDir(string? configuredDir, string envVar, string[] subdirs, params string[] anyExecutables)
    {
        if (!string.IsNullOrWhiteSpace(configuredDir) && anyExecutables.Any(e => FindInDir(configuredDir, e) != null))
            return configuredDir;

        var env = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(env) && anyExecutables.Any(e => FindInDir(env, e) != null))
            return env;

        foreach (var sub in subdirs)
        {
            var dir = Path.Combine(AppContext.BaseDirectory, sub);
            if (anyExecutables.Any(e => FindInDir(dir, e) != null))
                return dir;
        }

        foreach (var exe in anyExecutables)
        {
            var found = FindOnPath(exe);
            if (found != null) return Path.GetDirectoryName(found);
        }
        return null;
    }

    public static async Task<(int Code, string Output)> RunCaptureAsync(
        string fileName,
        IEnumerable<string> args,
        IDictionary<string, string>? env = null,
        int timeoutMs = 120_000)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null)
            foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

        try
        {
            using var p = new Process { StartInfo = psi };
            p.Start();
            var stdOut = p.StandardOutput.ReadToEndAsync();
            var stdErr = p.StandardError.ReadToEndAsync();
            var wait = p.WaitForExitAsync();
            var done = await Task.WhenAny(wait, Task.Delay(timeoutMs));
            if (done != wait)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (-1, $"执行超时（{timeoutMs}ms）：{Path.GetFileName(fileName)}");
            }
            var output = (await stdOut) + (await stdErr);
            return (p.ExitCode, output);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    public static Process StartLogged(
        string name,
        string fileName,
        IEnumerable<string> args,
        IDictionary<string, string>? env,
        string workingDirectory,
        string logPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // 经 launchd / 桌面壳启动时 GUI 进程可能没有 LANG/LC_ALL，PostgreSQL 会报
        // "postmaster became multithreaded during startup" 并退出；未设置时补一个有效 locale。
        // 注意：缺失的键直接索引会抛 KeyNotFoundException，必须用 TryGetValue。
        psi.Environment.TryGetValue("LC_ALL", out var lcAll);
        psi.Environment.TryGetValue("LANG", out var lang);
        if (string.IsNullOrWhiteSpace(lcAll))
            lcAll = string.IsNullOrWhiteSpace(lang) ? "en_US.UTF-8" : lang;
        if (string.IsNullOrWhiteSpace(lang))
            lang = lcAll;
        psi.Environment["LC_ALL"] = lcAll;
        psi.Environment["LANG"] = lang;
        if (env != null)
            foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

        var writer = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        var gate = new object();
        void Append(string? line)
        {
            if (line == null) return;
            lock (gate)
            {
                try { writer.WriteLine($"[{DateTime.Now:HH:mm:ss}] [{name}] {line}"); } catch { }
            }
        }

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => Append(e.Data);
        p.ErrorDataReceived += (_, e) => Append(e.Data);
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    public static bool IsPortOpen(string host, int port, int timeoutMs = 300)
    {
        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync(host, port);
            if (!task.Wait(timeoutMs)) return false;
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> WaitTcpAsync(string host, int port, TimeSpan timeout, Process? watch = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (watch != null && watch.HasExited) return false;
            if (IsPortOpen(host, port, 400)) return true;
            await Task.Delay(300);
        }
        return false;
    }

    public static async Task<bool> WaitHttpAsync(string url, TimeSpan timeout, Process? watch = null)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (watch != null && watch.HasExited) return false;
            try
            {
                using var resp = await http.GetAsync(url);
                if (resp.IsSuccessStatusCode) return true;
            }
            catch { }
            await Task.Delay(500);
        }
        return false;
    }

    public static void SendTerminate(Process p)
    {
        try
        {
            if (p.HasExited) return;
            if (OperatingSystem.IsWindows())
            {
                using var killer = Process.Start(new ProcessStartInfo("taskkill", $"/PID {p.Id} /T")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                killer?.WaitForExit(3000);
            }
            else
            {
                using var killer = Process.Start(new ProcessStartInfo("/bin/kill", $"-TERM {p.Id}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                killer?.WaitForExit(3000);
            }
        }
        catch { }
    }

    public static async Task StopProcessAsync(Process? p, int timeoutMs = 10_000)
    {
        if (p == null) return;
        try
        {
            if (p.HasExited) return;
            SendTerminate(p);
            var wait = p.WaitForExitAsync();
            if (await Task.WhenAny(wait, Task.Delay(timeoutMs)) != wait)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                await Task.WhenAny(wait, Task.Delay(3000));
            }
        }
        catch { }
    }

    public static void OpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("cmd", $"/c start \"\" \"{url}\"") { UseShellExecute = false, CreateNoWindow = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", new[] { url }) { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo("xdg-open", new[] { url }) { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            LauncherLog.Warn($"无法自动打开浏览器：{ex.Message}，请手动访问 {url}");
        }
    }
}
