namespace Managers.Settings;

/// <summary>
/// Jellyfin 兼容 API 设置。默认关闭；部署环境在 appsettings.json 的 Jellyfin:* 覆盖。
/// 用户名密码只存在于部署配置，绝不入库。
/// </summary>
public static class JellyfinSetting
{
    public static bool Enabled = false;
    public static int Port = 3400;
    public static string Host = "0.0.0.0";
    public static string Username = "";
    public static string Password = "";
    /// <summary>可选：直接指定 AccessToken，跳过由用户名密码派生（供固定 token 场景）。</summary>
    public static string AccessToken = "";
    public static bool AllowNonLan = false;
    public static string ServerName = "HomeAvServer";
    public static string LibraryName = "AV";
    /// <summary>可选：显式指定 Jellyfin 对外暴露的目录（白名单，路径前缀匹配）。
    /// 留空 = 沿用 drives-config 派生的扫描目录（仅 keep/fin）。用于 Mac 挂载路径与 Windows 本地盘符不同时各自配置。</summary>
    public static List<string> Directories = new();
    public static int ScanIntervalSeconds = 300;
    /// <summary>元数据字典刷新间隔（分钟）；0 = 仅启动时载入一次。</summary>
    public static int MetadataRefreshMinutes = 60;
    public static int ItemLimitDefault = 100;
    public static int ItemLimitMax = 10000;
}