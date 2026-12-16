using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace HomeAvServer;

/// <summary>
/// 「喜爱」番号（全局共享，DB favorite_codes 表，经 Management API /api/favorites*）。
/// 规则与后端 FavoriteCode.Normalize 一致：统一小写带连字符（VDD100 / vdd_100 → vdd-100），
/// 带后缀原样保留各自独立（vdd-100a、vdd-100-c）。
/// </summary>
public partial class Main
{
    private HashSet<string> _favoriteCodes = new(StringComparer.OrdinalIgnoreCase);
    private bool _favoritesLoaded;

    private static string NormalizeFavoriteCode(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim().ToLowerInvariant();
        s = s.Replace('_', '-').Replace('－', '-').Replace('—', '-').Replace('–', '-');
        s = Regex.Replace(s, @"\s+", "-");
        s = Regex.Replace(s, @"-{2,}", "-").Trim('-');
        if (s.Length == 0) return "";
        if (!s.Contains('-'))
        {
            var m = Regex.Match(s, @"^(.+?[a-z])(\d.*)$");
            if (m.Success) s = m.Groups[1].Value + "-" + m.Groups[2].Value;
        }
        return s;
    }

    private bool IsFavoriteCode(string code)
    {
        var n = NormalizeFavoriteCode(code);
        return n.Length > 0 && _favoriteCodes.Contains(n);
    }

    private void ApplyFavoriteCodes(IEnumerable<string> codes)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (codes != null)
        {
            foreach (var c in codes)
            {
                var n = NormalizeFavoriteCode(c);
                if (n.Length > 0) set.Add(n);
            }
        }
        _favoriteCodes = set;
        _favoritesLoaded = true;
    }

    /// <summary>从服务端拉取喜爱列表（force=false 且已加载则跳过）。</summary>
    private async Task LoadFavoritesAsync(bool force = false)
    {
        if (_favoritesLoaded && !force) return;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            var resp = await http.GetFromJsonAsync<FavoritesResponse>($"{ConfigBase}/api/favorites", CfgJson);
            if (resp?.Codes != null) ApplyFavoriteCodes(resp.Codes);
        }
        catch { /* 网络失败保持旧值 */ }
    }

    /// <summary>切换单个番号的喜爱状态，返回新状态。</summary>
    private async Task<bool> ToggleFavoriteCodeAsync(string code)
    {
        var norm = NormalizeFavoriteCode(code);
        if (norm.Length == 0) return false;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            var resp = await http.PostAsJsonAsync($"{ConfigBase}/api/favorites/toggle", new { code = norm });
            if (!resp.IsSuccessStatusCode) return IsFavoriteCode(norm);
            var r = await resp.Content.ReadFromJsonAsync<FavoriteToggleResponse>(CfgJson);
            if (r?.Codes != null) ApplyFavoriteCodes(r.Codes);
            else if (r != null)
            {
                if (r.Favorited) _favoriteCodes.Add(norm);
                else _favoriteCodes.Remove(norm);
            }
            return r?.Favorited ?? IsFavoriteCode(norm);
        }
        catch
        {
            return IsFavoriteCode(norm);
        }
    }

    /// <summary>批量添加喜爱，返回规范化后的已提交番号列表。</summary>
    private async Task<List<string>> AddFavoriteCodesAsync(IEnumerable<string> rawCodes)
    {
        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawCodes ?? Enumerable.Empty<string>())
        {
            var n = NormalizeFavoriteCode(raw);
            if (n.Length > 0 && seen.Add(n)) normalized.Add(n);
        }
        if (normalized.Count == 0) return normalized;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var resp = await http.PostAsJsonAsync($"{ConfigBase}/api/favorites/add", new { codes = normalized });
            if (resp.IsSuccessStatusCode)
            {
                var r = await resp.Content.ReadFromJsonAsync<FavoriteAddResponse>(CfgJson);
                if (r?.Codes != null) ApplyFavoriteCodes(r.Codes);
                else if (r?.Added != null) ApplyFavoriteCodes(_favoriteCodes.Concat(r.Added));
            }
        }
        catch { /* 失败提示由调用方展示状态 */ }
        return normalized;
    }

    public class FavoritesResponse
    {
        public List<string> Codes { get; set; }
    }

    public class FavoriteToggleResponse
    {
        public string Code { get; set; }
        public bool Favorited { get; set; }
        public List<string> Codes { get; set; }
    }

    public class FavoriteAddResponse
    {
        public List<string> Added { get; set; }
        public List<string> Codes { get; set; }
    }
}
