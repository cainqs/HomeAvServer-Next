using System.Net;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace JavLibraryCrawler.Services;

/// <summary>
/// URL 任务的纯解析辅助：严格限定 JavLibrary / JavBus 域名、规范绝对 URL、
/// 从列表页 HTML 找“下一页”，以及按页面结构区分详情页/列表页。
/// </summary>
public static class CrawlUrlHelper
{
    public static bool TryClassifySource(string? rawUrl, out string source, out Uri? uri)
    {
        source = "";
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;

        var host = (parsed.Host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (host == "javlibrary.com" || host.EndsWith(".javlibrary.com", StringComparison.Ordinal))
        {
            source = "javlibrary";
            uri = parsed;
            return true;
        }
        if (host == "javbus.com" || host.EndsWith(".javbus.com", StringComparison.Ordinal))
        {
            source = "javbus";
            uri = parsed;
            return true;
        }
        return false;
    }

    public static string NormalizeAbsoluteUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return "";
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return "";
        var builder = new UriBuilder(uri) { Fragment = "" };
        return builder.Uri.AbsoluteUri;
    }

    public static string ResolveUrl(string baseUrl, string? href)
    {
        var decoded = WebUtility.HtmlDecode(href ?? "").Trim();
        if (decoded.Length == 0) return "";
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)) return NormalizeAbsoluteUrl(decoded);
        if (!Uri.TryCreate(baseUri, decoded, out var absolute)) return "";
        if (absolute.Scheme != Uri.UriSchemeHttp && absolute.Scheme != Uri.UriSchemeHttps) return "";
        var builder = new UriBuilder(absolute) { Fragment = "" };
        return builder.Uri.AbsoluteUri;
    }

    public static bool IsJavLibraryDetailDocument(HtmlDocument doc)
        => doc.DocumentNode.SelectSingleNode("//div[@id='video_id']") != null
           || doc.DocumentNode.SelectSingleNode("//div[@id='video_jacket']") != null
           || doc.DocumentNode.SelectSingleNode("//div[@id='video_title']") != null;

    public static bool IsJavBusDetailDocument(HtmlDocument doc)
        => doc.DocumentNode.SelectSingleNode("//a[contains(concat(' ', normalize-space(@class), ' '), ' bigImage ')]") != null
           || doc.DocumentNode.SelectSingleNode("//div[contains(@class, 'star-name')]") != null
           || doc.DocumentNode.SelectSingleNode("//div[contains(@class, 'movie-info')]") != null;

    public static string GetJavLibraryNextPageUrl(HtmlDocument doc, string currentUrl)
    {
        var next = doc.DocumentNode.SelectSingleNode(
            "//div[contains(concat(' ', normalize-space(@class), ' '), ' page_selector ')]//a[contains(concat(' ', normalize-space(@class), ' '), ' next ')]");
        return ResolveUrl(currentUrl, next?.GetAttributeValue("href", ""));
    }

    public static string GetJavBusNextPageUrl(HtmlDocument doc, string currentUrl)
    {
        var next = doc.DocumentNode.SelectSingleNode("//ul[contains(@class, 'pagination')]//a[@id='next']")
                   ?? doc.DocumentNode.SelectSingleNode("//a[@id='next']");
        return ResolveUrl(currentUrl, next?.GetAttributeValue("href", ""));
    }

    public static int GetPageNumber(string url, string source)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return 1;
        var queryMatch = Regex.Match(uri.Query, @"(?:[?&])(?:page|p)=(\d+)", RegexOptions.IgnoreCase);
        if (queryMatch.Success && int.TryParse(queryMatch.Groups[1].Value, out var qPage) && qPage > 0) return qPage;
        if (string.Equals(source, "javbus", StringComparison.OrdinalIgnoreCase))
        {
            var pathMatch = Regex.Match(uri.AbsolutePath, @"/(\d+)/?$");
            if (pathMatch.Success && int.TryParse(pathMatch.Groups[1].Value, out var pPage) && pPage > 0) return pPage;
        }
        return 1;
    }
}
