namespace JavLibraryCrawler.Services;

/// <summary>
/// 来源注册表：把「配置的 EnbabledSources 有序清单」解析成可用的 ISourceFetcher 实例列表。
/// 所有爬虫走这里拿来源顺序，不再在调用侧硬编码 javlibrary/javbus。
/// </summary>
public sealed class SourceFetcherRegistry
{
    /// <summary>
    /// 按 <c>CrawlerSetting.EnabledSources</c> 有序解析出的 siteId 序列快照（index 即查询偏好位次，越小越优先）。
    /// 供 <c>DatabaseService</c> 构造「来源优先排序」用——DatabaseService 不能依赖本注册表（循环依赖：
    /// 注册表→fetcher→DatabaseService），故暴露静态快照。进程内唯一单例构造时填充一次，先于任何查询。
    /// </summary>
    public static IReadOnlyList<int> SiteIdOrder = Array.Empty<int>();

    private readonly IReadOnlyDictionary<string, ISourceFetcher> _byKey;

    public SourceFetcherRegistry(IEnumerable<ISourceFetcher> fetchers)
    {
        _byKey = fetchers.ToDictionary(f => f.SourceKey, StringComparer.OrdinalIgnoreCase);
        SiteIdOrder = Ordered().Select(f => f.SiteId).ToList();
    }

    /// <summary>
    /// 按 <c>CrawlerSetting.EnabledSources</c> 的有序列表返回可用 fetcher。
    /// 配置中缺失 / 未注册的键会被静默跳过（优雅降级），顺序即查询/互爬偏好顺序。
    /// </summary>
    public IReadOnlyList<ISourceFetcher> Ordered()
    {
        var list = new List<ISourceFetcher>();
        foreach (var key in CrawlerSetting.EnabledSources)
        {
            if (_byKey.TryGetValue(key, out var f)) list.Add(f);
        }
        return list;
    }

    /// <summary>按 SourceKey 取来源；未注册或未启用返回 null。</summary>
    public ISourceFetcher? TryGet(string key)
        => !string.IsNullOrEmpty(key) && _byKey.TryGetValue(key, out var v) ? v : null;

    /// <summary>按 SourceKey 取来源；未注册抛异常（调用方应先用 TryGet 或 Ordered）。</summary>
    public ISourceFetcher Get(string key) => _byKey[key];
}