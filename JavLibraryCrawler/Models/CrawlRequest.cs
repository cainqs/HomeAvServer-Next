namespace JavLibraryCrawler.Models;

public class CrawlRequest
{
    public string Source { get; set; } = "javlibrary";
    public int Pages { get; set; } = 1;
}