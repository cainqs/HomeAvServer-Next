using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using JavLibraryCrawler;
using Managers.Settings;

namespace Managers.Helper;

/// <summary>Windows 媒体主机（远程电源目标）的结构化在线状态。</summary>
public sealed class PowerStatus
{
    public bool Enabled { get; set; }
    public string Name { get; set; } = "Windows 主机";
    public string MacAddress { get; set; } = "";
    public string Broadcast { get; set; } = "";
    public int WolPort { get; set; }
    public string CheckHost { get; set; } = "";
    public int CheckPort { get; set; } = 445;
    public bool Online { get; set; }
    /// <summary>online / offline / unknown（未配置 CheckHost 时为 unknown）。</summary>
    public string State { get; set; } = "unknown";
    /// <summary>是否启用了远程电源在线检测（Enabled && CheckHost 非空）；未启用时依赖 Windows 主机的功能不做拦截。</summary>
    public bool Monitoring { get; set; }
    public bool WakeConfigured { get; set; }
    public bool ShutdownConfigured { get; set; }
    public string SshTarget { get; set; } = "";
    public string ShutdownCommand { get; set; } = "";
    public string RebootCommand { get; set; } = "";
    public bool AutoWakeOnSync { get; set; }
    /// <summary>最近一次实际 TCP 探测时间（Unix 秒）；0 = 尚未探测。</summary>
    public long LastChecked { get; set; }
    /// <summary>true = 本次结果来自短 TTL 缓存（未发起新连接）。</summary>
    public bool Cached { get; set; }
    public string Error { get; set; } = "";

    public PowerStatus Clone() => (PowerStatus)MemberwiseClone();
}

/// <summary>「Wake-on-LAN 后等待上线」的结果。</summary>
public sealed class PowerWakeWaitResult
{
    public bool Ok { get; set; }
    public bool Sent { get; set; }
    public bool Online { get; set; }
    public List<int> Ports { get; set; } = new();
    public long WaitedMs { get; set; }
    public string Message { get; set; } = "";
    public string Error { get; set; } = "";
}

/// <summary>
/// 远程电源 / Windows 媒体主机在线状态中心（全项目唯一实现）：
///   - 在线探测：TCP 连接 CheckHost:CheckPort（默认 445）成功即视为在线；
///   - 状态查询带短 TTL 缓存 + 并发去重（仪表盘等 5 秒轮询不会每次都建立 TCP 连接）；
///   - WOL 魔术包发送（唯一实现；兼容旧配置项仅作为广播地址/端口回退）；
///   - SSH 关机/重启；
///   - 「开机后等待上线」辅助（WaitUntilOnlineAsync / WakeAndWaitOnlineAsync），供需要的调用方显式使用；
///   - 供依赖 Windows 主机/SMB 挂载/Everything 的功能快速判断主机是否离线（GetOfflineHostStatusAsync）。
/// 配置来自 runtime-config.json 的 Power 段（<see cref="PowerSetting"/>）。
/// </summary>
public static class PowerControlService
{
    private static readonly Regex MacRegex = new(
        @"^([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}$",
        RegexOptions.Compiled);

    /// <summary>在线状态短 TTL 缓存（毫秒级连接探测的节流；刷新按钮/显式 force 可绕过缓存）。</summary>
    public static readonly TimeSpan StatusCacheTtl = TimeSpan.FromSeconds(6);

    private const int ProbeTimeoutMs = 1200;
    private static readonly object StatusGate = new();
    private static PowerStatus _cachedStatus;
    private static DateTime _cachedAtUtc = DateTime.MinValue;
    private static Task<PowerStatus> _inflightProbe;
    private static long _cacheGeneration;

    public static bool IsValidMac(string mac) => !string.IsNullOrWhiteSpace(mac) && MacRegex.IsMatch(mac.Trim());

    /// <summary>是否启用了远程电源在线检测（Enabled 且配置了 CheckHost）；未启用时依赖方不拦截，保持旧行为。</summary>
    public static bool IsMonitoringEnabled =>
        PowerSetting.Enabled && !string.IsNullOrWhiteSpace(PowerSetting.CheckHost);

    /// <summary>
    /// 解析 WOL 参数：优先 Power 段，留空/0 时兼容回退到旧配置
    /// （runtime-config wol 段 / appsettings Crawler:WolBroadcast、Management:WakeOnLanPort）。
    /// </summary>
    public static (string Mac, string Broadcast, int Port) ResolveWolConfig()
    {
        var mac = (PowerSetting.MacAddress ?? "").Trim();
        var broadcast = !string.IsNullOrWhiteSpace(PowerSetting.Broadcast)
            ? PowerSetting.Broadcast.Trim()
            : (CrawlerSetting.WolBroadcast ?? "").Trim();
        var port = PowerSetting.WolPort > 0 ? PowerSetting.WolPort : ManagementSetting.WakeOnLanPort;
        return (mac, broadcast, port);
    }

    /// <summary>清空状态缓存（配置变更、发送唤醒后调用），下一次查询会重新探测。</summary>
    public static void InvalidateStatusCache()
    {
        lock (StatusGate)
        {
            _cacheGeneration++;
            _cachedStatus = null;
            _cachedAtUtc = DateTime.MinValue;
        }
    }

    /// <summary>
    /// 查询结构化在线状态：短 TTL 缓存 + 并发去重（同一时刻只发起一个 TCP 探测）。
    /// force=true 绕过缓存立即探测（仍与已在进行的探测合并）。
    /// </summary>
    public static async Task<PowerStatus> GetStatusAsync(bool force = false, CancellationToken ct = default)
    {
        Task<PowerStatus> pending;
        lock (StatusGate)
        {
            if (!force && _cachedStatus != null && DateTime.UtcNow - _cachedAtUtc < StatusCacheTtl)
            {
                var cached = _cachedStatus.Clone();
                cached.Cached = true;
                return cached;
            }

            if (_inflightProbe == null)
            {
                var generation = _cacheGeneration;
                var task = ProbeAndCacheAsync(generation);
                _inflightProbe = task;
                if (task.IsCompleted)
                {
                    // 已同步完成（例如未配置检测地址时不会真正发起连接）：不要留下已完成的任务占位
                    _inflightProbe = null;
                }
                else
                {
                    _ = task.ContinueWith(t =>
                    {
                        lock (StatusGate)
                        {
                            if (ReferenceEquals(_inflightProbe, t)) _inflightProbe = null;
                        }
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                pending = task;
            }
            else
            {
                pending = _inflightProbe;
            }
        }
        return await pending.WaitAsync(ct);
    }

    private static async Task<PowerStatus> ProbeAndCacheAsync(long generation)
    {
        var status = await ProbeStatusAsync();
        lock (StatusGate)
        {
            if (generation == _cacheGeneration)
            {
                _cachedStatus = status;
                _cachedAtUtc = DateTime.UtcNow;
            }
        }
        var copy = status.Clone();
        copy.Cached = false;
        return copy;
    }

    private static async Task<PowerStatus> ProbeStatusAsync()
    {
        var (mac, broadcast, port) = ResolveWolConfig();
        var checkHost = (PowerSetting.CheckHost ?? "").Trim();
        var checkPort = PowerSetting.CheckPort > 0 ? PowerSetting.CheckPort : 445;
        var online = false;
        var error = "";
        if (checkHost.Length > 0)
        {
            try { online = await IsTcpReachableAsync(checkHost, checkPort, ProbeTimeoutMs); }
            catch (Exception ex) { error = ex.Message; }
        }

        return new PowerStatus
        {
            Enabled = PowerSetting.Enabled,
            Name = string.IsNullOrWhiteSpace(PowerSetting.Name) ? "Windows 主机" : PowerSetting.Name.Trim(),
            MacAddress = mac,
            Broadcast = broadcast,
            WolPort = port,
            CheckHost = checkHost,
            CheckPort = checkPort,
            Online = online,
            State = checkHost.Length == 0 ? "unknown" : (online ? "online" : "offline"),
            Monitoring = IsMonitoringEnabled,
            WakeConfigured = IsValidMac(mac) && broadcast.Length > 0,
            ShutdownConfigured = !string.IsNullOrWhiteSpace(PowerSetting.ShutdownSshTarget),
            SshTarget = (PowerSetting.ShutdownSshTarget ?? "").Trim(),
            ShutdownCommand = string.IsNullOrWhiteSpace(PowerSetting.ShutdownCommand) ? "shutdown /s /f /t 5" : PowerSetting.ShutdownCommand.Trim(),
            RebootCommand = string.IsNullOrWhiteSpace(PowerSetting.RebootCommand) ? "shutdown /r /t 5" : PowerSetting.RebootCommand.Trim(),
            AutoWakeOnSync = PowerSetting.AutoWakeOnSync,
            LastChecked = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Cached = false,
            Error = error
        };
    }

    /// <summary>
    /// 依赖 Windows 主机的功能调用：仅当启用了远程电源在线检测且主机离线时返回离线状态；
    /// 未启用/未配置检测地址/主机在线时返回 null（调用方继续原逻辑）。
    /// </summary>
    public static async Task<PowerStatus> GetOfflineHostStatusAsync(CancellationToken ct = default)
    {
        if (!IsMonitoringEnabled) return null;
        var status = await GetStatusAsync(false, ct);
        return status.Online ? null : status;
    }

    /// <summary>用于提示/日志的离线原因文案。</summary>
    public static string DescribeOffline(PowerStatus status)
    {
        var name = status == null || string.IsNullOrWhiteSpace(status.Name) ? "Windows 主机" : status.Name;
        if (status != null && !string.IsNullOrWhiteSpace(status.CheckHost))
            return $"{name}离线（{status.CheckHost}:{status.CheckPort} 不可达）";
        return $"{name}离线";
    }

    /// <summary>TCP 连接成功即视为在线（如 SMB 445 / SSH 22）。</summary>
    public static async Task<bool> IsTcpReachableAsync(string host, int port, int timeoutMs = 1200)
    {
        if (string.IsNullOrWhiteSpace(host) || port <= 0) return false;
        try
        {
            using var tcp = new TcpClient();
            var task = tcp.ConnectAsync(host.Trim(), port);
            if (await Task.WhenAny(task, Task.Delay(timeoutMs)) != task) return false;
            await task;
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 「开机后等待上线」辅助：按 pollInterval（默认 3 秒）强制重新探测，直到在线或超时。
    /// 未配置 CheckHost 时无法判断上线，直接返回 false。
    /// </summary>
    public static async Task<bool> WaitUntilOnlineAsync(TimeSpan timeout, TimeSpan? pollInterval = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(PowerSetting.CheckHost)) return false;
        var interval = pollInterval.HasValue && pollInterval.Value > TimeSpan.Zero
            ? pollInterval.Value
            : TimeSpan.FromSeconds(3);
        var deadline = DateTime.UtcNow + (timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var status = await GetStatusAsync(force: true, ct);
            if (status.Online) return true;
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return false;
            await Task.Delay(remaining < interval ? remaining : interval, ct);
        }
    }

    /// <summary>
    /// 发送 WOL 魔术包并等待主机上线（显式辅助方法，供手动「唤醒并等待」或定时自动唤醒开关使用）。
    /// 不会在定时同步中默认调用；是否自动唤醒由 PowerSetting.AutoWakeOnSync 控制。
    /// </summary>
    public static async Task<PowerWakeWaitResult> WakeAndWaitOnlineAsync(TimeSpan timeout, TimeSpan? pollInterval = null, CancellationToken ct = default)
    {
        var result = new PowerWakeWaitResult();
        var sw = Stopwatch.StartNew();
        try
        {
            result.Ports = await WakeAsync(ct);
            result.Sent = result.Ports.Count > 0;
            var hasCheck = !string.IsNullOrWhiteSpace(PowerSetting.CheckHost);
            if (!hasCheck)
            {
                var st = await GetStatusAsync(force: true, ct);
                result.Online = st.Online;
                result.Ok = result.Sent;
                result.Message = result.Sent
                    ? "已发送开机魔术包（未配置在线检测地址，无法确认是否上线）"
                    : "魔术包发送失败";
                return result;
            }

            result.Online = await WaitUntilOnlineAsync(timeout, pollInterval, ct);
            result.Ok = result.Online;
            result.Message = result.Online
                ? $"已发送开机魔术包，主机已上线（等待 {sw.Elapsed.TotalSeconds:0.#} 秒）"
                : $"已发送开机魔术包，但等待 {timeout.TotalSeconds:0} 秒仍未上线";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Error = ex.Message;
            result.Message = $"唤醒失败：{ex.Message}";
        }
        finally
        {
            result.WaitedMs = sw.ElapsedMilliseconds;
        }
        return result;
    }

    /// <summary>使用当前配置发送 WOL 魔术包并清空状态缓存。返回实际发送成功的端口列表。</summary>
    public static async Task<List<int>> WakeAsync(CancellationToken ct = default)
    {
        var (mac, broadcast, port) = ResolveWolConfig();
        var sent = await SendMagicPacketAsync(mac, broadcast, port, ct);
        InvalidateStatusCache();
        return sent;
    }

    /// <summary>
    /// 发送 Wake-on-LAN 魔术包。同时发往配置端口与标准 9/7 端口（不同网卡固件接受的端口不同）。
    /// 返回实际发送成功的端口列表。
    /// </summary>
    public static async Task<List<int>> SendMagicPacketAsync(string mac, string broadcast, int port, CancellationToken ct = default)
    {
        if (!IsValidMac(mac))
            throw new ArgumentException("MAC 地址格式无效（应类似 00:03:EE:00:1E:D0）");
        var broadcastText = (broadcast ?? "").Trim();
        if (broadcastText.Length == 0 || !IPAddress.TryParse(broadcastText, out var ip))
            throw new ArgumentException("WOL 广播地址无效（应类似 192.168.50.255）");

        var macBytes = ParseMac(mac.Trim());
        var packet = new byte[17 * 6];
        for (var i = 0; i < 6; i++) packet[i] = 0xFF;
        for (var i = 1; i <= 16; i++)
            Array.Copy(macBytes, 0, packet, i * 6, 6);

        var ports = new List<int>();
        if (port > 0) ports.Add(port);
        foreach (var p in new[] { 9, 7 })
            if (!ports.Contains(p)) ports.Add(p);

        using var udp = new UdpClient();
        udp.EnableBroadcast = true;
        var sent = new List<int>();
        foreach (var p in ports)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await udp.SendAsync(packet, packet.Length, new IPEndPoint(ip, p));
                sent.Add(p);
            }
            catch { /* 单个端口失败不影响其它端口 */ }
        }
        if (sent.Count == 0)
            throw new InvalidOperationException("魔术包发送失败（请检查广播地址与本机网络）");
        return sent;
    }

    private static byte[] ParseMac(string mac)
    {
        var hex = mac.Replace(":", "").Replace("-", "");
        var bytes = new byte[6];
        for (var i = 0; i < 6; i++)
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        return bytes;
    }

    /// <summary>通过本机 ssh 客户端在目标机执行命令（BatchMode，不交互输密码）。</summary>
    public static async Task<(int Code, string Output, string Error, bool TimedOut)> RunSshAsync(
        string target, int port, string command, string keyPath, int timeoutMs, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ssh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("ConnectTimeout=8");
        psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");
        if (port > 0) { psi.ArgumentList.Add("-p"); psi.ArgumentList.Add(port.ToString()); }
        if (!string.IsNullOrWhiteSpace(keyPath)) { psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(keyPath.Trim()); }
        psi.ArgumentList.Add(target);
        psi.ArgumentList.Add(command);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ssh");
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });

        var timedOut = false;
        var wait = p.WaitForExitAsync(ct);
        if (await Task.WhenAny(wait, Task.Delay(timeoutMs, ct)) != wait)
        {
            timedOut = true;
            try { p.Kill(true); } catch { }
        }
        string stdout = "", stderr = "";
        try { stdout = (await outTask).Trim(); } catch { }
        try { stderr = (await errTask).Trim(); } catch { }
        return (timedOut ? -1 : p.ExitCode, stdout, stderr, timedOut);
    }
}
