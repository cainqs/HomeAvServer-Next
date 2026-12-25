using System.Globalization;
using System.Text;

namespace JavLibraryCrawler.Services;

/// <summary>
/// 将 Redis avfiles 索引导出为 CSV 明细。本地（everything）与 115 使用同一套列，
/// 输出 UTF-8 BOM + CRLF，方便 Excel/WPS 直接打开中文文件名。
/// </summary>
public static class AvFileCsvExporter
{
    public static readonly string[] Headers =
    {
        "文件名",
        "文件大小（字节）",
        "番号",
        "番号前缀",
        "格式",
        "来源",
        "路径/目录"
    };

    public static byte[] BuildCsv(IEnumerable<AvFileEntry> entries, string source)
    {
        if (entries == null) throw new ArgumentNullException(nameof(entries));

        var normalizedSource = (source ?? "").Trim().ToLowerInvariant();
        var sourceLabel = normalizedSource == AvFileSources.D115 ? "115" : "本地";
        var ordered = entries
            .Where(e => e != null)
            .OrderBy(e => NormalizeCode(e.Code), StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.FileName ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Path ?? "", StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder(256 + ordered.Count * 160);
        AppendRow(sb, Headers);

        foreach (var entry in ordered)
        {
            var fileName = entry.FileName ?? "";
            var code = NormalizeCode(entry.Code);
            AppendRow(sb,
                fileName,
                entry.FileSize.ToString(CultureInfo.InvariantCulture),
                code,
                PrefixOf(code),
                FormatOf(fileName),
                sourceLabel,
                entry.Path ?? "");
        }

        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var preamble = Encoding.UTF8.GetPreamble();
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    public static string NormalizeCode(string code) => (code ?? "").Trim().ToLowerInvariant();

    /// <summary>番号前缀：取首个 "-" 之前的部分（vdd-100 → VDD）。</summary>
    public static string PrefixOf(string code)
    {
        var normalized = NormalizeCode(code);
        var idx = normalized.IndexOf('-');
        return (idx > 0 ? normalized[..idx] : normalized).Trim().ToUpperInvariant();
    }

    public static string FormatOf(string fileName)
    {
        var ext = Path.GetExtension((fileName ?? "").Trim()).TrimStart('.');
        return ext.ToLowerInvariant();
    }

    private static void AppendRow(StringBuilder sb, params string[] cells)
    {
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(EscapeCell(cells[i]));
        }
        sb.Append("\r\n");
    }

    private static string EscapeCell(string value)
    {
        value ??= "";
        // 防止 Excel/WPS 把以公式前缀开头的文件名/路径当公式执行。
        if (value.Length > 0 && (value[0] == '=' || value[0] == '+' || value[0] == '-' || value[0] == '@'
                                 || value[0] == '\t' || value[0] == '\r'))
        {
            value = "'" + value;
        }

        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        return value;
    }
}
