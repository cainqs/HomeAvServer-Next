using System.Text;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Tests;

public class AvFileCsvExporterTests
{
    [Fact]
    public void BuildCsv_LocalEntry_ContainsRequestedFieldsAndBom()
    {
        var bytes = AvFileCsvExporter.BuildCsv(new[]
        {
            new AvFileEntry
            {
                FileName = "vdd-100 中文, \"测试\".MKV",
                FileSize = 123456789,
                Code = "VDD-100",
                Source = AvFileSources.Everything,
                Path = @"G:\Keep\vdd-100 中文, ""测试"".MKV"
            }
        }, AvFileSources.Everything);

        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(
            "文件名,文件大小（字节）,番号,番号前缀,格式,来源,路径/目录",
            lines[0]);
        Assert.Contains("\"vdd-100 中文, \"\"测试\"\".MKV\"", lines[1]);
        Assert.Contains(",123456789,vdd-100,VDD,mkv,本地,", lines[1]);
    }

    [Fact]
    public void BuildCsv_115Entry_UsesSameColumnsAndMissingCodeStaysEmpty()
    {
        var bytes = AvFileCsvExporter.BuildCsv(new[]
        {
            new AvFileEntry
            {
                FileName = "无番号.MP4",
                FileSize = 42,
                Code = "",
                Source = AvFileSources.D115,
                Path = "AV/FIN/待整理"
            }
        }, AvFileSources.D115);

        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("无番号.MP4,42,,,mp4,115,AV/FIN/待整理", lines[1]);
    }

    [Theory]
    [InlineData("vdd-100", "VDD")]
    [InlineData("T28-572", "T28")]
    [InlineData("NO_DASH", "NO_DASH")]
    [InlineData("", "")]
    public void PrefixOf_ReturnsTextBeforeFirstDash(string code, string expected)
    {
        Assert.Equal(expected, AvFileCsvExporter.PrefixOf(code));
    }
}
