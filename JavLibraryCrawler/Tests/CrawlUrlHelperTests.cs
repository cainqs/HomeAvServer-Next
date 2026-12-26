using HtmlAgilityPack;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Tests;

public class CrawlUrlHelperTests
{
    [Theory]
    [InlineData("https://www.javlibrary.com/cn/vl_star.php?s=aagua", "javlibrary")]
    [InlineData("https://javlibrary.com/cn/?v=jav123", "javlibrary")]
    [InlineData("https://www.javbus.com/ABF-411", "javbus")]
    [InlineData("http://javbus.com/star/ws2", "javbus")]
    public void TryClassifySource_AcceptsOnlyTargetSites(string url, string expected)
    {
        Assert.True(CrawlUrlHelper.TryClassifySource(url, out var source, out var uri));
        Assert.Equal(expected, source);
        Assert.NotNull(uri);
    }

    [Theory]
    [InlineData("https://javbus.com.evil.example/star/ws2")]
    [InlineData("https://evil.example/?next=https://javbus.com/star/ws2")]
    [InlineData("ftp://www.javbus.com/ABF-411")]
    [InlineData("不是 URL")]
    public void TryClassifySource_RejectsInvalidOrNonTargetUrls(string url)
    {
        Assert.False(CrawlUrlHelper.TryClassifySource(url, out _, out _));
    }

    [Fact]
    public void JavLibraryNextUrl_UsesPageOwnNextLink()
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(@"
<div class=""page_selector"">
  <a class=""page"" href=""/cn/vl_star.php?&amp;mode=&amp;s=aagua&amp;page=2"">2</a>
  <a class=""page next"" href=""/cn/vl_star.php?&amp;mode=&amp;s=aagua&amp;page=2"">下一页</a>
  <a class=""page last"" href=""/cn/vl_star.php?&amp;mode=&amp;s=aagua&amp;page=300"">&gt;&gt;|</a>
</div>");

        var next = CrawlUrlHelper.GetJavLibraryNextPageUrl(
            doc, "https://www.javlibrary.com/cn/vl_star.php?s=aagua");

        Assert.Contains("vl_star.php", next);
        Assert.Contains("s=aagua", next);
        Assert.EndsWith("page=2", next);
    }

    [Fact]
    public void JavBusNextUrl_ResolvesRelativeLinkAndStopsAtLastPage()
    {
        var withNext = new HtmlDocument();
        withNext.LoadHtml(@"<ul class=""pagination pagination-lg""><li><a id=""next"" href=""/star/ws2/2"">下一頁</a></li></ul>");
        Assert.Equal(
            "https://www.javbus.com/star/ws2/2",
            CrawlUrlHelper.GetJavBusNextPageUrl(withNext, "https://www.javbus.com/star/ws2"));

        var lastPage = new HtmlDocument();
        lastPage.LoadHtml(@"<ul class=""pagination pagination-lg""><li class=""active""><a href=""/star/ws2/4"">4</a></li></ul>");
        Assert.Equal("", CrawlUrlHelper.GetJavBusNextPageUrl(lastPage, "https://www.javbus.com/star/ws2/4"));
    }

    [Fact]
    public void DetailDocumentDetection_DistinguishesListPages()
    {
        var jlDetail = new HtmlDocument();
        jlDetail.LoadHtml(@"<div id=""video_id""><td class=""text"">VDD-100</td></div>");
        var jlList = new HtmlDocument();
        jlList.LoadHtml(@"<div class=""video""><div class=""id"">VDD-100</div></div><div class=""page_selector""></div>");
        Assert.True(CrawlUrlHelper.IsJavLibraryDetailDocument(jlDetail));
        Assert.False(CrawlUrlHelper.IsJavLibraryDetailDocument(jlList));

        var jbDetail = new HtmlDocument();
        jbDetail.LoadHtml(@"<a class=""bigImage""><img src=""cover.jpg""></a><div class=""star-name"">Actor</div>");
        var jbList = new HtmlDocument();
        jbList.LoadHtml(@"<a class=""movie-box"" href=""https://www.javbus.com/ABF-411""></a>");
        Assert.True(CrawlUrlHelper.IsJavBusDetailDocument(jbDetail));
        Assert.False(CrawlUrlHelper.IsJavBusDetailDocument(jbList));
    }

    [Theory]
    [InlineData("https://www.javlibrary.com/cn/vl_star.php?s=aagua&page=7", "javlibrary", 7)]
    [InlineData("https://www.javbus.com/star/ws2/3", "javbus", 3)]
    [InlineData("https://www.javbus.com/ABF-411", "javbus", 1)]
    public void GetPageNumber_ReadsQueryOrJavBusPath(string url, string source, int expected)
    {
        Assert.Equal(expected, CrawlUrlHelper.GetPageNumber(url, source));
    }
}
