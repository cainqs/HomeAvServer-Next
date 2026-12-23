namespace Managers.Settings;

/// <summary>
/// 远程电源 / Windows 媒体主机在线状态配置（runtime-config.json 的 <c>Power</c> 段）。
/// 唯一实现见 <see cref="Managers.Helper.PowerControlService"/>（WOL 魔术包、TCP 在线探测、SSH 关机/重启、状态缓存）。
/// 旧配置项 <c>Crawler:WolBroadcast</c> / <c>Management:WakeOnLanPort</c>（以及 runtime-config.json 的 <c>wol</c> 段）
/// 仅作为兼容回退：本段 <see cref="Broadcast"/> / <see cref="WolPort"/> 留空 / 0 时由 PowerControlService 读取，
/// 不再存在第二套 WOL 发送逻辑。
/// </summary>
public static class PowerSetting
{
    public static bool Enabled = false;
    public static string Name = "Windows 主机";
    public static string MacAddress = "";
    /// <summary>WOL 广播地址；留空时回退到旧配置（runtime-config wol.broadcast / appsettings Crawler:WolBroadcast）。</summary>
    public static string Broadcast = "";
    /// <summary>WOL 端口；0 = 回退到旧配置（wol.port / Management:WakeOnLanPort）。发送时同时覆盖该端口与标准 9/7 端口。</summary>
    public static int WolPort = 0;
    /// <summary>在线探测地址（TCP 连接成功即视为在线）与端口（如 SMB 445 / SSH 22）。</summary>
    public static string CheckHost = "";
    public static int CheckPort = 445;
    /// <summary>SSH 目标（~/.ssh/config 里的别名或 user@host），用于远程关机/重启。</summary>
    public static string ShutdownSshTarget = "";
    public static int ShutdownSshPort = 22;
    public static string ShutdownCommand = "shutdown /s /f /t 5";
    public static string RebootCommand = "shutdown /r /t 5";
    /// <summary>SSH 私钥路径；留空 = 使用 ssh 默认密钥 / ssh-agent / ~/.ssh/config。</summary>
    public static string SshKeyPath = "";
    /// <summary>
    /// 每 2 小时定时 AV 文件索引同步发现 Windows 主机离线时，是否自动发送 WOL 并等待上线。
    /// 默认关闭（保留「Windows NAS 按需开机省电」的项目初衷）；仅影响定时周期，不影响启动扫描与手动触发。
    /// </summary>
    public static bool AutoWakeOnSync = false;
}
