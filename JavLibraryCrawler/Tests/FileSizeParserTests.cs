namespace JavLibraryCrawler.Tests;

/// <summary>
/// FileSizeParser 行为锁定（§2.3-1）：合并了 DatabaseService.ParseFileSizeToBytes 与
/// MagnetSearchService 内解析逻辑，Managers/Helper/Utility 两份旧实现为死代码已删除。
/// 用例全部使用二进制可精确表示的数值，断言确定。
/// </summary>
public class FileSizeParserTests
{
    [Theory]
    [InlineData("1.5GB", 1610612736L)]          // 1.5 * 2^30
    [InlineData("1.5 GB", 1610612736L)]         // 数值与单位间允许空格
    [InlineData("1.5gb", 1610612736L)]          // 不区分大小写
    [InlineData("1.5GiB", 1610612736L)]
    [InlineData("1.25GB", 1342177280L)]         // 5/4 * 2^30
    [InlineData("512 MiB", 536870912L)]         // 512 * 2^20
    [InlineData("100MB", 104857600L)]
    [InlineData("500KB", 512000L)]
    [InlineData("2T", 2199023255552L)]          // 2 * 2^40，无 B 单字母
    [InlineData("2TB", 2199023255552L)]
    [InlineData("512", 512L)]                   // 无单位按字节
    [InlineData("0", 0L)]
    [InlineData("", 0L)]
    [InlineData("abc", 0L)]
    public void ParseToBytes_ShouldReturnExpectedBytes(string size, long expected)
    {
        Assert.Equal(expected, FileSizeParser.ParseToBytes(size));
    }

    [Fact]
    public void ParseToBytes_Null_ReturnsZero()
    {
        Assert.Equal(0L, FileSizeParser.ParseToBytes(null));
    }

    [Fact]
    public void ParseToBytes_WhitespaceOnly_ReturnsZero()
    {
        Assert.Equal(0L, FileSizeParser.ParseToBytes("   "));
    }
}
