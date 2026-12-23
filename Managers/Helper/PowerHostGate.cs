using JavLibraryCrawler.Services;
using Managers.Settings;

namespace Managers.Helper;

/// <summary>
/// 把统一的 <see cref="PowerControlService"/> 以 <see cref="IHostPowerGate"/> 暴露给 JavLibraryCrawler 的
/// 后台服务（AvFileSyncService / DashboardController），避免两个程序集之间出现第二套电源判断逻辑。
/// 由宿主在 DI 中注册为单例。
/// </summary>
public sealed class PowerHostGate : IHostPowerGate
{
    public bool IsMonitoringEnabled => PowerControlService.IsMonitoringEnabled;

    public bool AutoWakeOnSync => PowerSetting.AutoWakeOnSync;

    public async Task<HostPowerOfflineInfo> GetOfflineInfoAsync(CancellationToken ct = default)
    {
        var status = await PowerControlService.GetOfflineHostStatusAsync(ct);
        if (status == null) return null;
        return new HostPowerOfflineInfo
        {
            Name = status.Name,
            CheckHost = status.CheckHost,
            CheckPort = status.CheckPort,
            WakeConfigured = status.WakeConfigured,
            Reason = PowerControlService.DescribeOffline(status)
        };
    }

    public async Task<HostWakeAttempt> WakeAndWaitOnlineAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        try
        {
            var res = await PowerControlService.WakeAndWaitOnlineAsync(timeout, null, ct);
            return new HostWakeAttempt
            {
                Online = res.Online,
                WaitedMs = res.WaitedMs,
                Message = res.Message
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new HostWakeAttempt { Online = false, Message = ex.Message };
        }
    }
}
