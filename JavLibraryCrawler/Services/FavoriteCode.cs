using System.Text.RegularExpressions;

namespace JavLibraryCrawler.Services;

/// <summary>
/// 「喜爱」番号规范化：统一小写带连字符（如 VDD100 / vdd_100 → vdd-100），
/// 带后缀的原样保留各自独立（vdd-100a、vdd-100-c）。
/// 前端（web TS / mac Swift）有同规则实现，改动需三端同步。
/// </summary>
public static class FavoriteCode
{
    public static string Normalize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim().ToLowerInvariant();
        s = s.Replace('_', '-').Replace('－', '-').Replace('—', '-').Replace('–', '-');
        s = Regex.Replace(s, @"\s+", "-");
        s = Regex.Replace(s, @"-{2,}", "-").Trim('-');
        if (s.Length == 0) return "";
        if (!s.Contains('-'))
        {
            // 没有连字符时在「字母前缀 + 数字」之间补连字符：vdd100 → vdd-100，300maan123 → 300maan-123
            var m = Regex.Match(s, @"^(.+?[a-z])(\d.*)$");
            if (m.Success) s = m.Groups[1].Value + "-" + m.Groups[2].Value;
        }
        return s;
    }

    public static List<string> NormalizeMany(IEnumerable<string> raw)
    {
        var list = new List<string>();
        if (raw == null) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in raw)
        {
            var n = Normalize(r);
            if (n.Length > 0 && seen.Add(n)) list.Add(n);
        }
        return list;
    }
}
