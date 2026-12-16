namespace JavLibraryCrawler;

/// <summary>抓取反爬后端：FlareSolverr（默认，保持现行为）或 Scrapling（常驻 Python 抓取服务）。</summary>
public enum CrawlerFetchMode
{
    FlareSolverr,
    Scrapling
}

/// <summary>
/// javlibrary 爬虫服务的运行时配置（PostgreSQL / Redis / Bark / Everything / 代理 / WOL / 抓取方式）。
/// 由宿主在 <c>Managers.Settings.AppConfig.Initialize</c> 时从 appsettings.json 的 <c>Crawler:</c>
/// 段填充；默认空值，各服务对空值降级（不连接 / 不推送 / 不搜索），避免把机密硬编码进源码。
/// </summary>
public static class CrawlerSetting
{
    // 抓取反爬后端
    /// <summary>当前抓取方式；由 fetcher-config.json（运行时配置）覆盖 appsettings 默认值。</summary>
    public static CrawlerFetchMode FetchMode = CrawlerFetchMode.FlareSolverr;

    /// <summary>FlareSolverr 服务地址（§3.4 常量收敛；原硬编码于 FlareSolverrClient / MagnetSearchService）。</summary>
    public static string FlareSolverrUrl = "http://127.0.0.1:9099/v1";

    /// <summary>Scrapling 常驻抓取服务地址（fetcher_server.py，headless）。worker 端口从该端口起。</summary>
    public static string ScraplingUrl = "http://127.0.0.1:9098";

    /// <summary>Scrapling fetcher 并发 worker 数（每个 = 一个独立 headless 会话进程）。</summary>
    public static int ScraplingWorkers = 4;

    /// <summary>
    /// 磁力搜索并发上限（每个任务内）。sukebei 反爬对并发敏感：4 路并行曾触发整个出口 IP 被限流
    /// （所有 sukebei IP 连接被重置/超时）。独立于页面抓取并发，页面抓取仍用 ScraplingWorkers。
    /// </summary>
    public static int MagnetSearchConcurrency = 2;

    /// <summary>每次磁力搜索之间的最小间隔（毫秒），进一步压低对 sukebei 的请求速率。</summary>
    public static int MagnetSearchDelayMs = 2000;

    /// <summary>
    /// 各 worker 的实际端口：从 ScraplingUrl 端口起连续取，跳过 FlareSolverr 端口（9099）。
    /// 客户端（ScraplingFetcherClient）与服务端（ScraplingService）共用此单一来源，避免端口漂移。
    /// </summary>
    public static int[] ScraplingWorkerPorts
    {
        get
        {
            var basePort = new Uri(ScraplingUrl).Port;
            var flarePort = new Uri(FlareSolverrUrl).Port;
            var workers = Math.Max(1, ScraplingWorkers);
            var ports = new List<int>(workers);
            for (int p = basePort; ports.Count < workers; p++)
            {
                if (p == flarePort) continue;
                ports.Add(p);
            }
            return ports.ToArray();
        }
    }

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
    public static List<string> EverythingTargetDrives = new();
    public static List<string> EverythingTargetFolders = new();

    // OpenClash 代理切换
    public static string ProxyBaseUrl = "";
    public static string ProxyToken = "";
    public static string ProxyGroupName = "";

    // Wake-on-LAN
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
