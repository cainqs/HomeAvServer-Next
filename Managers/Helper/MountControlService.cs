using System.Diagnostics;
using System.Text.RegularExpressions;
using Managers.Settings;

namespace Managers.Helper;

/// <summary>单个受管盘挂载点的检测结果。</summary>
public sealed class MountDriveStatus
{
    public string Letter { get; set; } = "";
    public string MountPath { get; set; } = "";
    /// <summary>是否为实际挂载点（macOS/Linux 解析 mount 输出；Windows 检查盘符/目录可用）。</summary>
    public bool Mounted { get; set; }
    /// <summary>挂载点目录是否存在。</summary>
    public bool MountPathExists { get; set; }
}

/// <summary>受管盘（drives-config.json）挂载状态汇总。</summary>
public sealed class MountsStatus
{
    public int TotalCount { get; set; }
    public int MountedCount { get; set; }
    public bool AllMounted { get; set; }
    public List<MountDriveStatus> Drives { get; set; } = new();
    /// <summary>当前平台是否支持从仪表盘一键恢复挂载（macOS 且存在挂载脚本）。</summary>
    public bool RecoverSupported { get; set; }
    public string RecoverScript { get; set; } = "";
    public string Platform { get; set; } = "";
}

/// <summary>恢复挂载操作结果。</summary>
public sealed class MountRecoverResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public MountsStatus Status { get; set; } = new();
}

/// <summary>
/// 受管盘挂载状态检测与恢复（仪表盘「挂载状态」卡片）。
///   - 状态：读取 DriveConfigStore.Drives，解析系统 mount 输出判断每个挂载点是否真实挂载；
///   - 恢复：macOS 优先通过 launchd 重启挂载看门狗（com.homeavserver.mount-smb），
///     否则直接执行项目内 scripts/mount-smb.sh（可被 HOMEAV_MOUNT_SCRIPT 覆盖），并等待挂载结果。
/// 只读检测，不改写 drives-config.json 或挂载脚本。
/// </summary>
public static class MountControlService
{
    private const string LaunchAgentLabel = "com.homeavserver.mount-smb";
    private const string LaunchAgentPlist = "Library/LaunchAgents/com.homeavserver.mount-smb.plist";

    private static readonly Regex MountLineRegex = new(@" on (.+?) \([^)]*\)\s*$", RegexOptions.Compiled);

    public static string ResolveRecoverScript()
    {
        var env = (Environment.GetEnvironmentVariable("HOMEAV_MOUNT_SCRIPT") ?? "").Trim();
        if (env.Length > 0) return env;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) home = Environment.GetEnvironmentVariable("HOME") ?? "";
        if (string.IsNullOrWhiteSpace(home)) return "";

        // 1) 以 LaunchAgent plist 的 ProgramArguments[1] 为准（当前指向项目 scripts/mount-smb.sh）
        var fromPlist = ReadLaunchAgentScript(home);
        if (fromPlist.Length > 0 && File.Exists(fromPlist)) return fromPlist;

        // 2) 兜底：项目内脚本 → 旧 ~/Scripts/mount-smb.sh
        var candidates = new[]
        {
            Path.Combine(home, "Code", "HomeAvServer-Next", "scripts", "mount-smb.sh"),
            Path.Combine(home, "Scripts", "mount-smb.sh"),
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate)) return candidate;
        }
        return fromPlist.Length > 0 ? fromPlist : candidates[0];
    }

    private static string ReadLaunchAgentScript(string home)
    {
        try
        {
            var plist = Path.Combine(home, LaunchAgentPlist);
            if (!File.Exists(plist)) return "";
            var text = File.ReadAllText(plist);
            var block = Regex.Match(text, @"<key>ProgramArguments</key>\s*<array>(.*?)</array>", RegexOptions.Singleline);
            if (!block.Success) return "";
            var strings = Regex.Matches(block.Groups[1].Value, @"<string>(.*?)</string>", RegexOptions.Singleline);
            if (strings.Count < 2) return "";
            return strings[1].Groups[1].Value.Trim();
        }
        catch
        {
            return "";
        }
    }

    public static MountsStatus GetStatus()
    {
        var drives = DriveConfigStore.Drives?.ToList() ?? new List<ManagedDrive>();
        var platform = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : OperatingSystem.IsLinux() ? "linux" : "other";

        var mountedPaths = OperatingSystem.IsWindows()
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : ReadMountedPaths();

        var list = new List<MountDriveStatus>(drives.Count);
        foreach (var d in drives)
        {
            var path = (d.MountPath ?? "").Trim();
            if (path.Length == 0) continue;
            var exists = Directory.Exists(path);
            bool mounted;
            if (OperatingSystem.IsWindows())
            {
                mounted = exists && IsWindowsDriveReady(path);
            }
            else
            {
                mounted = mountedPaths.Contains(NormalizePath(path));
            }
            list.Add(new MountDriveStatus
            {
                Letter = (d.Letter ?? "").Trim(),
                MountPath = path,
                Mounted = mounted,
                MountPathExists = exists,
            });
        }

        var script = ResolveRecoverScript();
        return new MountsStatus
        {
            TotalCount = list.Count,
            MountedCount = list.Count(x => x.Mounted),
            AllMounted = list.Count > 0 && list.All(x => x.Mounted),
            Drives = list,
            RecoverSupported = OperatingSystem.IsMacOS() && script.Length > 0 && File.Exists(script),
            RecoverScript = script,
            Platform = platform,
        };
    }

    /// <summary>触发恢复挂载并等待结果（最多约 10 秒）。</summary>
    public static async Task<MountRecoverResult> RecoverAsync(CancellationToken ct = default)
    {
        var status = GetStatus();
        if (OperatingSystem.IsWindows())
        {
            return new MountRecoverResult
            {
                Ok = status.AllMounted,
                Message = status.AllMounted ? "所有受管盘均可用" : "Windows 盘符由系统管理，无需恢复挂载",
                Status = status,
            };
        }

        var script = ResolveRecoverScript();
        var scriptExists = script.Length > 0 && File.Exists(script);
        if (!scriptExists)
        {
            return new MountRecoverResult
            {
                Ok = false,
                Message = "未找到挂载恢复脚本（scripts/mount-smb.sh）",
                Status = status,
            };
        }

        var triggered = false;
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (home.Length > 0 && File.Exists(Path.Combine(home, LaunchAgentPlist)))
            {
                var uid = Environment.GetEnvironmentVariable("UID");
                if (string.IsNullOrWhiteSpace(uid)) uid = GetUid();
                if (!string.IsNullOrWhiteSpace(uid))
                {
                    var (code, _, _) = await RunProcessAsync(
                        "launchctl", new[] { "kickstart", "-k", $"gui/{uid}/{LaunchAgentLabel}" }, 5000, ct)
                        .ConfigureAwait(false);
                    triggered = code == 0;
                }
            }
        }

        if (!triggered)
        {
            // 直接执行脚本；NAS 不可达时脚本自身会退避，这里只等 12 秒，超时后终止，交由下次刷新/看门狗继续。
            var (_, _, timedOut) = await RunProcessAsync("/bin/bash", new[] { script }, 12000, ct)
                .ConfigureAwait(false);
            triggered = true;
            _ = timedOut;
        }

        // 等待挂载稳定：最多约 8 秒，全部挂上即提前结束。
        var deadline = DateTime.UtcNow.AddSeconds(8);
        var latest = GetStatus();
        while (DateTime.UtcNow < deadline && !latest.AllMounted && !ct.IsCancellationRequested)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            latest = GetStatus();
        }

        var ok = latest.AllMounted;
        var message = ok
            ? $"已恢复挂载：全部 {latest.TotalCount} 个盘已挂载"
            : $"已触发恢复挂载：当前 {latest.MountedCount}/{latest.TotalCount} 已挂载（若仍未挂上，请检查 Windows 主机是否在线）";
        return new MountRecoverResult { Ok = ok, Message = message, Status = latest };
    }

    private static string GetUid()
    {
        try
        {
            var psi = new ProcessStartInfo("id", "-u")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            var output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(2000);
            return output;
        }
        catch
        {
            return "";
        }
    }

    private static bool IsWindowsDriveReady(string path)
    {
        try
        {
            if (Path.GetPathRoot(path)?.Length == 3) return new DriveInfo(Path.GetPathRoot(path)!).IsReady;
            return Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static HashSet<string> ReadMountedPaths()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var (code, output, _) = RunProcessAsync(OperatingSystem.IsMacOS() ? "/sbin/mount" : "mount", Array.Empty<string>(), 4000, CancellationToken.None)
            .GetAwaiter().GetResult();
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return set;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var m = MountLineRegex.Match(line);
            if (m.Success) set.Add(NormalizePath(m.Groups[1].Value));
        }
        return set;
    }

    private static string NormalizePath(string path)
    {
        var p = (path ?? "").Trim();
        if (p.Length > 1) p = p.TrimEnd('/');
        return p;
    }

    private static async Task<(int Code, string Output, bool TimedOut)> RunProcessAsync(
        string fileName, IEnumerable<string> args, int timeoutMs, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return (-1, "", false);
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            var waitTask = p.WaitForExitAsync(timeoutCts.Token);
            try
            {
                await waitTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (-1, "", true);
            }
            var output = (await outTask.ConfigureAwait(false)) + (await errTask.ConfigureAwait(false));
            return (p.ExitCode, output, false);
        }
        catch
        {
            return (-1, "", false);
        }
    }
}
