namespace JavLibraryCrawler.Services;

/// <summary>
/// 宿主注入的 Windows 媒体主机在线门禁（由 Managers.Helper.PowerHostGate 实现，内部委托给唯一的
/// PowerControlService）。JavLibraryCrawler 不直接依赖 Managers，因此通过该接口使用统一电源状态：
///   - 仅当启用了远程电源在线检测时 <see cref="IsMonitoringEnabled"/> 为 true；
///   - 未注册实现时（例如独立测试宿主），所有依赖功能按旧行为执行，不做拦截。
/// </summary>
public interface IHostPowerGate
{
    /// <summary>是否启用了远程电源在线检测（Enabled 且配置了 CheckHost）。</summary>
    bool IsMonitoringEnabled { get; }

    /// <summary>定时 AV 文件索引同步是否允许自动 WOL（默认关闭）。</summary>
    bool AutoWakeOnSync { get; }

    /// <summary>返回离线状态与原因；主机在线或未启用监控时返回 null。</summary>
    Task<HostPowerOfflineInfo?> GetOfflineInfoAsync(CancellationToken ct = default);

    /// <summary>发送 WOL 并等待主机上线（供 AutoWakeOnSync 开启的定时周期调用）。</summary>
    Task<HostWakeAttempt> WakeAndWaitOnlineAsync(TimeSpan timeout, CancellationToken ct = default);
}

public sealed class HostPowerOfflineInfo
{
    public string Name { get; set; } = "Windows 主机";
    public string CheckHost { get; set; } = "";
    public int CheckPort { get; set; } = 445;
    public bool WakeConfigured { get; set; }
    /// <summary>可直接展示的离线原因，如「Windows 主机离线（x.x.x.x:445 不可达）」。</summary>
    public string Reason { get; set; } = "";
}

public sealed class HostWakeAttempt
{
    public bool Online { get; set; }
    public long WaitedMs { get; set; }
    public string Message { get; set; } = "";
}
