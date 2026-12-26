using JavLibraryCrawler.Models;

namespace JavLibraryCrawler.Services;

/// <summary>
/// 单一 AV 来源站点（JavLibrary / JavBus / 未来新源）的统一契约。
/// 爬虫对「来源」的处理全部经由此接口 + SourceFetcherRegistry + CrawlerSetting.EnabledSources 配置化驱动，
/// 不在调用侧硬编码 javlibrary/javbus：
///   - 新增一个来源 = 实现本接口 + 注册为 ISourceFetcher + 把 SourceKey 加进配置的 EnabledSources 列表。
///   - 查询/互爬的顺序 = 配置的 EnabledSources 顺序（默认 javlibrary 在前）。
/// </summary>
public interface ISourceFetcher
{
    /// <summary>来源标识，必须与配置 `Crawler:EnabledSources` 列表中的条目一致（如 "javlibrary" / "javbus"）。</summary>
    string SourceKey { get; }

    /// <summary>
    /// 来源的稳定整数标识，写入 <c>videos.site</c>。各来源自行在实现里声明（javlibrary=0, javbus=1），
    /// 不设全局枚举 —— 新来源拿下一个未用的 id 即可，避免硬编码。
    /// </summary>
    int SiteId { get; }

    /// <summary>来源规范根 URL（构造关注链接、序列化用）。</summary>
    string BaseUrl { get; }

    /// <summary>按页码获取更新列表（并抓取各条目详情）。</summary>
    Task<VideoPageResult> GetUpdatesByPage(int page = 1, CancellationToken ct = default, int taskId = 0);

    /// <summary>按详情页 URL 抓取并返回完整视频信息。</summary>
    Task<Video?> GetVideoByUrl(string url, CancellationToken ct = default);

    /// <summary>
    /// 按用户提供的 JavLibrary / JavBus URL 抓取一页：自动区分详情页或列表页。
    /// 详情页返回已入库的 Video；列表页返回基础条目与页面自身的下一页 URL。
    /// </summary>
    Task<CrawlUrlPageResult> GetUrlPageAsync(string url, CancellationToken ct = default, int taskId = 0);

    /// <summary>按番号搜索（返回 0..N 个匹配视频；调用方负责写入 site 后再入库）。</summary>
    Task<List<Video>> SearchByCode(string code);
}

/// <summary>URL 任务抓取一页后的结果（detail / list / unknown）。</summary>
public class CrawlUrlPageResult
{
    public string Kind { get; set; } = "unknown";
    public Video? Video { get; set; }
    public List<Video> Videos { get; set; } = new();
    public int CurrentPage { get; set; } = 1;
    public int TotalPages { get; set; }
    public string NextPageUrl { get; set; } = "";
}
