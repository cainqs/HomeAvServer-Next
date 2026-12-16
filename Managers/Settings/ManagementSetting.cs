namespace Managers.Settings;

public class ManagementSetting
{
    public static int Port = 3200;
    public static string Host = "0.0.0.0";
    public static decimal RemoveFolderSizeGB = 0.5m;
    public static decimal PlayRecentSizeGB = 0.5m;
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