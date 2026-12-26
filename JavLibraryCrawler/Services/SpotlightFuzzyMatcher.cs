namespace JavLibraryCrawler.Services;

public sealed class SpotlightCandidate
{
    public string Code { get; set; } = "";
    public string FileName { get; set; } = "";
    public string FilePath { get; set; } = "";
    public long FileSize { get; set; }
}

public sealed class SpotlightRankedMatch
{
    public string Code { get; set; } = "";
    public string FileName { get; set; } = "";
    public string File { get; set; } = "";
    public long FileSize { get; set; }
    public int Score { get; set; }
}

/// <summary>
/// Spotlight 本地番号模糊搜索：忽略大小写/空格/连字符；按精确、前缀、包含、
/// 字符顺序子序列、Levenshtein 近似分级打分，按番号去重后最多返回 8 条。
/// </summary>
public static class SpotlightFuzzyMatcher
{
    public const int MaxResults = 8;

    public static List<SpotlightRankedMatch> Search(IEnumerable<SpotlightCandidate>? candidates, string? query, int limit = MaxResults)
    {
        var needle = Normalize(query);
        if (needle.Length == 0 || candidates == null) return new List<SpotlightRankedMatch>();
        limit = Math.Clamp(limit, 1, MaxResults);

        var best = new Dictionary<string, SpotlightRankedMatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (candidate == null) continue;
            var fileName = candidate.FileName ?? "";
            var code = string.IsNullOrWhiteSpace(candidate.Code)
                ? AvFileCode.ExtractCode(fileName)
                : candidate.Code.Trim().ToLowerInvariant();
            var normalizedCode = Normalize(code);
            var normalizedName = Normalize(Path.GetFileNameWithoutExtension(fileName));
            var score = Score(needle, normalizedCode);
            if (score == 0 && normalizedName.Length > 0)
                score = Math.Max(0, Score(needle, normalizedName) - 60);
            if (score <= 0) continue;

            var key = normalizedCode.Length > 0 ? "code:" + normalizedCode : "file:" + (candidate.FilePath ?? "");
            var ranked = new SpotlightRankedMatch
            {
                Code = code.Length > 0 ? code.ToUpperInvariant() : "",
                FileName = fileName,
                File = candidate.FilePath ?? "",
                FileSize = Math.Max(0, candidate.FileSize),
                Score = score
            };

            if (!best.TryGetValue(key, out var existing) ||
                ranked.Score > existing.Score ||
                (ranked.Score == existing.Score && ranked.FileSize > existing.FileSize))
            {
                best[key] = ranked;
            }
        }

        return best.Values
            .OrderByDescending(m => m.Score)
            .ThenByDescending(m => m.FileSize)
            .ThenBy(m => m.Code, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.FileName, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var chars = new List<char>(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch)) chars.Add(char.ToLowerInvariant(ch));
        }
        return new string(chars.ToArray());
    }

    private static int Score(string query, string candidate)
    {
        if (query.Length == 0 || candidate.Length == 0) return 0;
        if (candidate == query) return 1000;
        if (candidate.StartsWith(query, StringComparison.Ordinal))
            return 920 - Math.Min(80, Math.Abs(candidate.Length - query.Length) * 3);

        var containsAt = candidate.IndexOf(query, StringComparison.Ordinal);
        if (containsAt >= 0)
            return 820 - Math.Min(140, containsAt * 8 + Math.Abs(candidate.Length - query.Length) * 2);

        if (query.Length >= 3)
        {
            var subsequence = SubsequenceScore(query, candidate);
            if (subsequence > 0) return subsequence;

            var distance = Levenshtein(query, candidate);
            var allowed = query.Length >= 7 ? 2 : 1;
            if (distance <= allowed) return 520 - distance * 70;
        }
        return 0;
    }

    private static int SubsequenceScore(string query, string candidate)
    {
        var qi = 0;
        var first = -1;
        var previous = -1;
        var gaps = 0;
        for (var ci = 0; ci < candidate.Length && qi < query.Length; ci++)
        {
            if (candidate[ci] != query[qi]) continue;
            if (first < 0) first = ci;
            if (previous >= 0) gaps += ci - previous - 1;
            previous = ci;
            qi++;
        }
        if (qi != query.Length) return 0;
        return Math.Max(240, 690 - first * 6 - gaps * 10 - Math.Max(0, candidate.Length - query.Length) * 2);
    }

    private static int Levenshtein(string a, string b)
    {
        if (a == b) return 0;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}
