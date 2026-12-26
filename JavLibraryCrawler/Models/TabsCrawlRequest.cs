namespace JavLibraryCrawler.Models;

/// <summary>
/// 从 Chrome 标签页 / 粘贴 URL 发起的按番号抓取请求。
/// 每项指定来源（javlibrary / javbus）与详情页 URL。
/// </summary>
public class TabsCrawlRequest
{
    public List<TabItem> Items { get; set; } = new();
    /// <summary>列表页最多抓取页数；null 表示一直翻到站点末页。</summary>
    public int? MaxPages { get; set; }
}

public class TabItem
{
    public string Source { get; set; } = "";
    public string Url { get; set; } = "";
}
