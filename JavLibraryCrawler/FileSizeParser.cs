using System.Globalization;
using System.Text.RegularExpressions;

namespace JavLibraryCrawler;

/// <summary>
/// 文件大小字符串解析统一入口（§2.3）：合并 DatabaseService.ParseFileSizeToBytes 与
/// MagnetSearchService 内的解析逻辑；Managers/Helper/Utility 中两份旧实现为死代码，已删除。
/// 单位支持 K/KB/KiB、M/MB/MiB、G/GB/GiB、T/TB/TiB（不区分大小写，数值与单位间允许空格），
/// 解析失败或为空返回 0。行为由 JavLibraryCrawler/Tests/FileSizeParserTests.cs 锁定。
/// </summary>
public static partial class FileSizeParser
{
    [GeneratedRegex(@"^\s*([\d.]+)\s*(K|KB|KIB|M|MB|MIB|G|GB|GIB|T|TB|TIB)?", RegexOptions.IgnoreCase)]
    private static partial Regex SizeRegex();

    /// <summary>解析人类可读大小（如 "1.5GB"、"512 MiB"、"2T"）为字节数，失败或为空返回 0。</summary>
    public static long ParseToBytes(string? size)
    {
        if (string.IsNullOrWhiteSpace(size)) return 0;
        try
        {
            var match = SizeRegex().Match(size.Trim());
            if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return 0;

            var unit = match.Groups[2].Value.ToUpperInvariant();
            var multiplier = unit switch
            {
                "K" or "KB" or "KIB" => 1024L,
                "M" or "MB" or "MIB" => 1024L * 1024,
                "G" or "GB" or "GIB" => 1024L * 1024 * 1024,
                "T" or "TB" or "TIB" => 1024L * 1024 * 1024 * 1024,
                _ => 1L
            };
            return (long)(value * multiplier);
        }
        catch
        {
            return 0;
        }
    }
}
