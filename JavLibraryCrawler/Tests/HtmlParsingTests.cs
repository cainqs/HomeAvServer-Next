using HtmlAgilityPack;
using Xunit;

namespace JavLibraryCrawler.Tests;

public class HtmlParsingTests
{
    [Fact]
    public void ParseVideoList_ShouldParseMultipleVideos()
    {
        // Arrange
        var html = @"
<html>
<body>
<div class='video'>
    <div class='id'>ABC-001</div>
    <div class='title'>Test Video 1</div>
    <a href='./javabc001.html'></a>
    <img src='http://example.com/cover1.jpg'/>
    <date>2024-01-01</date>
</div>
<div class='video'>
    <div class='id'>ABC-002</div>
    <div class='title'>Test Video 2</div>
    <a href='./javabc002.html'></a>
    <img src='http://example.com/cover2.jpg'/>
    <date>2024-01-02</date>
</div>
</body>
</html>";

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var items = doc.DocumentNode.SelectNodes("//div[@class='video']");

        Assert.NotNull(items);
        Assert.Equal(2, items.Count);

        // First video
        var id1 = items[0].SelectSingleNode(".//div[@class='id']")?.InnerText.Trim();
        var title1 = items[0].SelectSingleNode(".//div[@class='title']")?.InnerText.Trim();
        Assert.Equal("ABC-001", id1);
        Assert.Equal("Test Video 1", title1);

        // Second video
        var id2 = items[1].SelectSingleNode(".//div[@class='id']")?.InnerText.Trim();
        var title2 = items[1].SelectSingleNode(".//div[@class='title']")?.InnerText.Trim();
        Assert.Equal("ABC-002", id2);
        Assert.Equal("Test Video 2", title2);
    }

    [Fact]
    public void ParseVideoList_ShouldHandleEmptyList()
    {
        var html = "<html><body></body></html>";
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var items = doc.DocumentNode.SelectNodes("//div[@class='video']");
        Assert.Null(items);
    }

    [Fact]
    public void ParseVideoDetail_ShouldDetectNoResult()
    {
        var html = @"
<html>
<body>
<div class='no-result'>No videos found</div>
</body>
</html>";

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var noResult = doc.DocumentNode.SelectSingleNode("//div[@class='no-result']");
        Assert.NotNull(noResult);
    }

    [Fact]
    public void ParseVideoDetail_ShouldParseDetailPage()
    {
        var html = @"
<html>
<head><title>ABC-001 - Test Title</title></head>
<body>
<div id='video_id'>
    <table>
        <tr><td class='header'>ID:</td><td class='text'>ABC-001</td></tr>
    </table>
</div>
<div id='video_title'>
    <h3>Test Video Title</h3>
</div>
<div id='video_date'>
    <span>Release Date:</span> 2024-01-15
</div>
<div id='video_maker'>
    <span>Maker:</span> Test Publisher
</div>
</body>
</html>";

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        // Parse code
        var codeNode = doc.DocumentNode.SelectSingleNode("//div[@id='video_id']//td[@class='text']");
        var code = codeNode?.InnerText.Trim();
        Assert.Equal("ABC-001", code);

        // Parse title
        var titleNode = doc.DocumentNode.SelectSingleNode("//div[@id='video_title']//h3");
        var title = titleNode?.InnerText.Trim();
        Assert.Equal("Test Video Title", title);
    }

    [Fact]
    public void ParseMagnetRows_ShouldParseMagnetLinks()
    {
        var html = @"
<html>
<body>
<table class='table table-bordered table-hover table-striped torrent-list'>
<tbody>
<tr>
    <td><a href='magnet:?xt=urn:btih:ABC123'>Download</a></td>
    <td>Test File</td>
    <td>1.5GB</td>
</tr>
<tr>
    <td><a href='magnet:?xt=urn:btih:DEF456'>Download</a></td>
    <td>Test File 2</td>
    <td>2.3GB</td>
</tr>
</tbody>
</table>
</body>
</html>";

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var rows = doc.DocumentNode.SelectNodes("//table[@class='table table-bordered table-hover table-striped torrent-list']//tbody//tr");
        Assert.NotNull(rows);
        Assert.Equal(2, rows.Count);

        var magnetLinks = new List<string>();
        foreach (var row in rows)
        {
            var magnetLink = row.SelectSingleNode(".//a[contains(@href, 'magnet:')]");
            if (magnetLink != null)
            {
                magnetLinks.Add(magnetLink.GetAttributeValue("href", ""));
            }
        }

        Assert.Equal(2, magnetLinks.Count);
        Assert.Contains("magnet:?xt=urn:btih:ABC123", magnetLinks);
        Assert.Contains("magnet:?xt=urn:btih:DEF456", magnetLinks);
    }
}