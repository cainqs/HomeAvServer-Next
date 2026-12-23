namespace Managers.Settings;

public class ManagementSetting
{
    public static int Port = 3200;
    public static string Host = "0.0.0.0";
    public static decimal RemoveFolderSizeGB = 0.5m;
    public static decimal PlayRecentSizeGB = 0.5m;
    /// <summary>是否提供文件控制功能（清理/重命名/保留/去重等修改文件操作）。服务器默认关闭；
    /// 关闭时服务器 Web 端与所连接客户端均不提供这些功能，读取类功能（补封面/番号播放等）不受影响。</summary>
    public static bool FileControlEnabled = false;
    /// <summary>旧 WOL 端口（兼容保留）：仅作为 runtime-config.json Power 段 WolPort 为 0 时的回退，统一由 PowerControlService 使用。</summary>
    public static int WakeOnLanPort = 30000;
    public static List<string> ManagedDrives { get; set; } = new();

    /// <summary>
    /// 挂载点所在目录（如 /path/to/mnt）。由 appsettings 的 Management:ManagedDrives
    /// 推导出的公共父目录，在 AppConfig 加载时一次性求值，之后不随 DriveConfigStore 的
    /// 增删驱动器而变。供 /api/browse 根级列出「所有挂载点」——否则删光驱动器后就无法
    /// 再浏览选择新的挂载路径。
    /// </summary>
    public static string? MountRoot;
}