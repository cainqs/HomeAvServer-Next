using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JavLibraryCrawler.Services;

public sealed class SmallModelHint
{
    public string Kind { get; set; } = "none"; // code / prefix / suffix / regex / none
    public string Pattern { get; set; } = "";
    public string Replacement { get; set; } = "";
    public string Code { get; set; } = "";
    public double Confidence { get; set; }
    public string Reason { get; set; } = "";
    public bool IsRegex => Kind.Equals("regex", StringComparison.OrdinalIgnoreCase);
}

/// <summary>服务端本地小模型调用（OpenAI 兼容 /v1/chat/completions 或 Ollama /api/chat）。</summary>
public static class SmallModelAnalyzer
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private static readonly Regex CodeRe = new(@"[A-Za-z]{2,10}\d{0,5}-\d{2,6}[A-Za-z]?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static async Task<SmallModelHint> AnalyzeFileNameAsync(string fileName, CancellationToken ct = default)
    {
        if (!SmallModelSetting.Enabled || string.IsNullOrWhiteSpace(SmallModelSetting.Url) || string.IsNullOrWhiteSpace(fileName))
            return null;
        var url = NormalizeUrl(SmallModelSetting.Url);
        var model = string.IsNullOrWhiteSpace(SmallModelSetting.Model) ? "avsub:qwen2.5-14b" : SmallModelSetting.Model.Trim();
        var system = "你是 AV 文件名解析助手。只输出 JSON，不要任何解释。根据原始文件名判断：\n" +
                     "1) 如果能明确识别出番号，输出 {\"kind\":\"code\",\"code\":\"ABC-123\",\"confidence\":0.0~1.0,\"reason\":\"简短原因\"}；\n" +
                     "2) 如果文件名含有固定的站点前缀/后缀/噪声（例如广告域名、括号标记、分辨率、编码、字幕标记等），输出 {\"kind\":\"prefix\"|\"suffix\"|\"regex\",\"pattern\":\"要去掉的原文片段或正则\",\"replacement\":\"\",\"confidence\":0.0~1.0,\"reason\":\"简短原因\"}；\n" +
                     "3) 无法判断输出 {\"kind\":\"none\",\"confidence\":0,\"reason\":\"原因\"}。\n" +
                     "不要编造番号；pattern 必须真实出现在文件名中，不要包含番号本身。";
        var user = $"原始文件名（无扩展名）：{fileName}";
        string content;
        try
        {
            if (url.Contains("/api/chat", StringComparison.OrdinalIgnoreCase))
            {
                var payload = new
                {
                    model,
                    stream = false,
                    format = "json",
                    options = new { temperature = 0 },
                    messages = new[]
                    {
                        new { role = "system", content = system },
                        new { role = "user", content = user }
                    }
                };
                using var resp = await Http.PostAsync(url, new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), ct);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                content = doc.RootElement.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
            }
            else
            {
                var payload = new
                {
                    model,
                    temperature = 0,
                    messages = new[]
                    {
                        new { role = "system", content = system },
                        new { role = "user", content = user }
                    }
                };
                using var resp = await Http.PostAsync(url, new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), ct);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                content = doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
                          choices[0].TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var c)
                    ? c.GetString() ?? "" : "";
            }
        }
        catch
        {
            return null;
        }

        var jsonText = ExtractJson(content);
        if (string.IsNullOrWhiteSpace(jsonText)) return null;
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            var kind = root.TryGetProperty("kind", out var k) ? (k.GetString() ?? "none").Trim().ToLowerInvariant() : "none";
            var hint = new SmallModelHint
            {
                Kind = kind,
                Pattern = root.TryGetProperty("pattern", out var p) ? (p.GetString() ?? "").Trim() : "",
                Replacement = root.TryGetProperty("replacement", out var r) ? (r.GetString() ?? "") : "",
                Code = root.TryGetProperty("code", out var c) ? (c.GetString() ?? "").Trim().ToUpperInvariant() : "",
                Reason = root.TryGetProperty("reason", out var rs) ? (rs.GetString() ?? "") : ""
            };
            if (root.TryGetProperty("confidence", out var cf) && cf.ValueKind == JsonValueKind.Number) hint.Confidence = cf.GetDouble();
            if (hint.Pattern.Length == 0 && hint.Code.Length == 0) hint.Kind = "none";
            if (hint.Kind == "code" && !CodeRe.IsMatch(hint.Code)) return null;
            return hint;
        }
        catch { return null; }
    }

    private static string NormalizeUrl(string raw)
    {
        var u = (raw ?? "").Trim();
        if (u.Length == 0) return "";
        if (u.Contains("/api/chat", StringComparison.OrdinalIgnoreCase) || u.Contains("/chat/completions", StringComparison.OrdinalIgnoreCase)) return u;
        u = u.TrimEnd('/');
        if (u.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return u + "/chat/completions";
        return u + "/v1/chat/completions";
    }

    private static string ExtractJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var t = text.Trim();
        // 去除 markdown code fence
        var fence = Regex.Match(t, @"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase);
        if (fence.Success) t = fence.Groups[1].Value.Trim();
        var start = t.IndexOf('{');
        var end = t.LastIndexOf('}');
        return start >= 0 && end > start ? t.Substring(start, end - start + 1) : "";
    }
}
