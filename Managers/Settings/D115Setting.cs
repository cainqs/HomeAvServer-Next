namespace Managers.Settings;

/// <summary>115 网盘集成配置。默认值对应本机常用部署；部署环境可在 appsettings.json 的 D115:* 覆盖。</summary>
public static class D115Setting
{
    /// <summary>115Chrome 的 --remote-debugging-port。</summary>
    public static int Port = 9300;

    /// <summary>离线下载任务的默认保存目录 id（wp_path_id）。0 表示根目录；可填具体目录 id 固定落地位置。</summary>
    public static string OfflineSavePathId = "0";

    /// <summary>是否启用周期会话保鲜（周期把 115 登录态写入共享 Redis）。默认开；WinForms 已 2026-12-03 起停用此服务，如需在其它宿主启用可读此开关。</summary>
    public static bool Enabled = true;

    /// <summary>刷新间隔（分钟）。默认 30；过期仅告警、不自动重登。</summary>
    public static int RefreshIntervalMinutes = 30;

    /// <summary>115Chrome 可执行文件路径；空则回退 DefaultChromePath。</summary>
    public static string ChromePath = "";

    /// <summary>默认 115Chrome 安装路径（本机 115 浏览器，按用户 LocalApplicationData 推导）。</summary>
    public static readonly string DefaultChromePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "115Chrome", "Application", "115chrome.exe");

    /// <summary>115Chrome 主浏览器 user-data-dir（真实登录所在）；空则回退 DefaultUserDataDir。
    /// 读取实时登录态需该浏览器以 --remote-debugging-port 运行，由 D115SessionRefreshService 负责拉起。</summary>
    public static string UserDataDir = "";

    /// <summary>默认主浏览器 user-data-dir（115Chrome 的 User Data，Default profile）。</summary>
    public static readonly string DefaultUserDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "115Chrome", "User Data");
}