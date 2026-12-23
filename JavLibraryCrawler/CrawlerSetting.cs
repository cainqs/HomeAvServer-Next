namespace JavLibraryCrawler;

/// <summary>
/// 抓取方式：仅保留自建 Builtin（先直连 HttpClient，遇到反爬/挑战时自动拉起本机 Chrome/Edge 无头浏览器经 CDP 抓取）。
/// 枚举保留用于兼容读取旧 fetcher-config.json；当前抓取按来源（JavLibrary/JavBus）独立配置 3 级优先级（直连 / FlareSolverr / 失败）。
/// </summary>
public enum CrawlerFetchMode
{
    Builtin = 0
}

/// <summary>
/// 单个来源（JavLibrary / JavBus）抓取优先级中的一个步骤：
/// Direct=直连抓取；FlareSolverr=使用 FlareSolverr 组件；Fail=直接失败（停止后续优先级）。
/// </summary>
public enum SourceFetchStep
{
    Direct = 0,
    FlareSolverr = 1,
    Fail = 2
}

/// <summary>
/// javlibrary 爬虫服务的运行时配置（PostgreSQL / Redis / Bark / Everything / 代理 / WOL / 抓取方式）。
/// 由宿主在 <c>Managers.Settings.AppConfig.Initialize</c> 时从 appsettings.json 的 <c>Crawler:</c>
/// 段填充；默认空值，各服务对空值降级（不连接 / 不推送 / 不搜索），避免把机密硬编码进源码。
/// </summary>
public static class CrawlerSetting
{
    // 抓取反爬后端
    /// <summary>抓取方式（固定自建 Builtin；兼容旧配置保留）。</summary>
    public static CrawlerFetchMode FetchMode = CrawlerFetchMode.Builtin;

    /// <summary>FlareSolverr 组件地址（如 http://127.0.0.1:9099/v1，可在配置中心按 Windows/Mac 客户端分别填写）；为空表示未配置组件。</summary>
    public static string FlareSolverrUrl = "";

    /// <summary>JavLibrary 抓取优先级（最多 3 步，默认：直连 → 失败 → 失败）。</summary>
    public static SourceFetchStep[] JavLibrarySteps = { SourceFetchStep.Direct, SourceFetchStep.Fail, SourceFetchStep.Fail };

    /// <summary>JavBus 抓取优先级（最多 3 步，默认：直连 → 失败 → 失败）。</summary>
    public static SourceFetchStep[] JavBusSteps = { SourceFetchStep.Direct, SourceFetchStep.Fail, SourceFetchStep.Fail };

    // ── 自建抓取（无头浏览器，经 CDP 驱动本机 Chrome/Edge）──
    /// <summary>浏览器可执行文件路径；留空自动探测系统 Chrome/Edge/Chromium（环境变量 HOMEAV_CRAWLER_BROWSER 可覆盖）。</summary>
    public static string BuiltinBrowserPath = "";
    /// <summary>是否无头运行（默认 true；仅调试时才关闭，关闭后可能弹出浏览器窗口）。</summary>
    public static bool BuiltinBrowserHeadless = true;
    /// <summary>单次浏览器抓取超时（秒），含首次 Cloudflare 挑战等待。</summary>
    public static int BuiltinBrowserTimeoutSeconds = 90;
    /// <summary>浏览器并发抓取上限（标签页数）。</summary>
    public static int BuiltinBrowserConcurrency = 2;
    /// <summary>浏览器持久化 profile 目录；留空使用数据目录下的 browser-profile（保存挑战通过的 cookie）。</summary>
    public static string BuiltinBrowserProfileDir = "";

    /// <summary>
    /// 磁力搜索并发上限（每个任务内）。sukebei 反爬对并发敏感：4 路并行曾触发整个出口 IP 被限流
    /// （所有 sukebei IP 连接被重置/超时）。独立于页面抓取并发，页面抓取仍用 BuiltinBrowserConcurrency。
    /// </summary>
    public static int MagnetSearchConcurrency = 2;

    /// <summary>每次磁力搜索之间的最小间隔（毫秒），进一步压低对 sukebei 的请求速率。</summary>
    public static int MagnetSearchDelayMs = 2000;

    // PostgreSQL
    public static string DbHost = "";
    public static int DbPort = 9097;
    public static string DbUsername = "";
    public static string DbPassword = "";
    public static string DbDatabase = "javlibrary";

    // Redis（爬虫 Cookie / 视频缓存）
    public static string RedisConnection = "";

    // Bark 推送（多 key：名称 → device_key，如 device1=设备A、device2=设备B）
    public static string BarkUrl = "";
    /// <summary>多个 Bark device key，按名称索引（如 "device1"、"device2"）。</summary>
    public static Dictionary<string, string> BarkKeys = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>默认发送目标（BarkKeys 中的名称）；默认 "device1"。</summary>
    public static string BarkDefaultKey = "device1";

    /// <summary>兼容旧配置：单一 BarkKey 读写默认目标（BarkDefaultKey）对应的 key。</summary>
    public static string BarkKey
    {
        get => BarkKeys.TryGetValue(BarkDefaultKey ?? "device1", out var k) ? k : "";
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
                BarkKeys[BarkDefaultKey ?? "device1"] = value.Trim();
        }
    }

    // 定时任务（可在配置页修改；默认保持原行为）
    /// <summary>是否启用每日定时爬取。</summary>
    public static bool CrawlEnabled = true;
    /// <summary>定时爬取的小时点（北京时间），默认 6/18（每天两次）。</summary>
    public static int[] CrawlHours = { 6, 18 };

    // Everything 文件搜索（网络盘）。AV 文件索引在爬虫启动时 + 每 2 小时扫描这些盘/文件夹（递归）。
    public static string EverythingBaseUrl = "";
    /// <summary>搜索模式：builtin（服务端文件系统扫描，跨平台）/ everything（Everything HTTP，Windows 可选）；空=自动（BaseUrl 非空用 everything，否则 builtin）。</summary>
    public static string EverythingMode = "";
    public static List<string> EverythingTargetDrives = new();
    public static List<string> EverythingTargetFolders = new();
    /// <summary>内置文件搜索/索引的本地扫描目录（由宿主 DriveConfigStore 派生：每个驱动器 × 全部约定俗成文件夹）。</summary>
    public static List<string> LocalScanFolders = new();

    // OpenClash 代理切换
    public static string ProxyBaseUrl = "";
    public static string ProxyToken = "";
    public static string ProxyGroupName = "";

    // Wake-on-LAN（兼容旧配置保留）：仅作为 runtime-config.json Power 段 Broadcast 为空时的回退，
    // 统一由 Managers.Helper.PowerControlService 读取/发送，不再有独立 WOL 实现。
    public static string WolBroadcast = "";

    // ===== 多来源爬取 =====
    /// <summary>
    /// 已启用来源的有序清单（来源 key，须匹配各 ISourceFetcher.SourceKey）。
    /// 顺序即查询/互爬偏好顺序（默认 javlibrary 在前）。新增来源 = 实现 ISourceFetcher + 注册 + 在此追加。
    /// 由 appsettings `Crawler:EnabledSources` 覆盖（非空才覆盖，兼容老配置）。
    /// </summary>
    public static List<string> EnabledSources = new() { "javlibrary", "javbus" };

    /// <summary>各来源的页游页数预算（job/main 路径），key 为 SourceKey。默认 javlibrary:20, javbus:10。</summary>
    public static Dictionary<string, int> PageBudgets = new Dictionary<string, int>
    {
        ["javlibrary"] = 20,
        ["javbus"] = 10,
    };

    /// <summary>完整的 Npgsql 连接串；未配置 DbHost 时返回空串（调用方降级）。</summary>
    public static string DbConnectionString =>
        string.IsNullOrEmpty(DbHost)
            ? ""
            : $"Host={DbHost};Port={DbPort};Username={DbUsername};Password={DbPassword};Database={DbDatabase}";
}
