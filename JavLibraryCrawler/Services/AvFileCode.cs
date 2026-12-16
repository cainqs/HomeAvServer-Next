using System.Text.RegularExpressions;

namespace JavLibraryCrawler.Services;

/// <summary>
/// AV 文件名 → 完整番号提取 + 视频扩展名判断。
/// 番号统一用 <see cref="FavoriteCode.Normalize"/> 规范化（小写、连字符），与「喜爱」/任务番号一致。
/// </summary>
public static class AvFileCode
{
    /// <summary>视频扩展名（与 Everything 扫描目标一致，不含前后的点）。</summary>
    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "avi", "mkv", "mov", "wmv", "flv", "webm", "m4v",
        "mpg", "mpeg", "ts", "mts", "m2ts", "vob", "ogm", "rmvb",
        "3gp", "3g2", "f4v", "iso", "img"
    };

    // 文件名开头的番号：KAAD-85 / XMOM-77 / MURIKURI-006 / T-28583 / UD-815R / T28-572 / 300MAAN-123 / 24ID-018
    private static readonly Regex LeadingCode = new(
        @"^((?:\d{2,4})?[A-Za-z]{1,10}\d{0,5}-\d{1,6}[A-Za-z]?)",
        RegexOptions.Compiled);

    // 文件名中段出现的番号（要求前后不是字母数字，避免把 042320_001-1pon-1080p 之类误判成番号）
    private static readonly Regex EmbeddedCode = new(
        @"(?<![A-Za-z0-9])((?:\d{2,4})?[A-Za-z]{2,10}-\d{2,6}[A-Za-z]?)(?![A-Za-z0-9])",
        RegexOptions.Compiled);

    public static bool IsVideoFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var ext = Path.GetExtension(fileName).TrimStart('.');
        return ext.Length > 0 && VideoExtensions.Contains(ext);
    }

    /// <summary>提取文件名中的完整番号（规范化后的小写形式）；提取不到返回空串。</summary>
    public static string ExtractCode(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "";
        // 只取文件名部分（兼容传入 Windows 完整路径的场景）
        var name = fileName;
        var slash = name.LastIndexOfAny(new[] { '/', '\\' });
        if (slash >= 0 && slash < name.Length - 1) name = name[(slash + 1)..];

        var m = LeadingCode.Match(name);
        if (!m.Success) m = EmbeddedCode.Match(name);
        return m.Success ? FavoriteCode.Normalize(m.Groups[1].Value) : "";
    }
}
