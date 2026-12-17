using Managers.Models;
using Newtonsoft.Json;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace HomeAvServerHeadless.ClientFiles;

/// <summary>
/// 客户端本机文件服务访问远端服务器的「元数据」客户端：
/// 仅用于 DB 元数据、播放历史、番号解析、索引刷新通知等非文件操作；
/// 客户端文件的读取/写入/扫描全部在本机完成。
/// </summary>
public sealed class ClientServerClient
{
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly HttpClient _http;

    public string BaseUrl { get; }

    public ClientServerClient(string serverUrl)
    {
        BaseUrl = (serverUrl ?? "").Trim().TrimEnd('/');
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
    }

    public bool HasServer => BaseUrl.Length > 0;

    private HttpRequestMessage BuildRequest(HttpMethod method, string path, object? body, string? token)
    {
        var req = new HttpRequestMessage(method, BaseUrl + path);
        if (!string.IsNullOrWhiteSpace(token))
            req.Headers.TryAddWithoutValidation("X-Auth-Token", token);
        if (body != null)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(body, JsonOptions);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        return req;
    }

    private async Task<T?> PostAsync<T>(string path, object body, string? token, int timeoutSeconds = 90) where T : class
    {
        if (!HasServer) return null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var req = BuildRequest(HttpMethod.Post, path, body, token);
            using var resp = await _http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                Console.WriteLine($"[client-files] server {path} -> HTTP {(int)resp.StatusCode}");
                return null;
            }
            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            return System.Text.Json.JsonSerializer.Deserialize<T>(text, JsonOptions);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[client-files] server {path} error: {ex.Message}");
            return null;
        }
    }

    public async Task<ServerSettingsResult> GetSettingsAsync(string? token)
    {
        if (!HasServer) return new ServerSettingsResult { Ok = false };
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var req = BuildRequest(HttpMethod.Get, "/api/settings", null, token);
            using var resp = await _http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return new ServerSettingsResult { Ok = false };
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            var result = new ServerSettingsResult { Ok = true };
            if (doc.RootElement.TryGetProperty("removeFolderSizeGB", out var r) && r.ValueKind == JsonValueKind.Number)
                result.RemoveFolderSizeGB = r.GetDecimal();
            if (doc.RootElement.TryGetProperty("playRecentSizeGB", out var p) && p.ValueKind == JsonValueKind.Number)
                result.PlayRecentSizeGB = p.GetDecimal();
            if (doc.RootElement.TryGetProperty("fileControlEnabled", out var f) && (f.ValueKind == JsonValueKind.True || f.ValueKind == JsonValueKind.False))
                result.FileControlEnabled = f.GetBoolean();
            return result;
        }
        catch
        {
            return new ServerSettingsResult { Ok = false };
        }
    }

    public async Task<PlayTabMetadataResponse> GetPlayTabMetadataAsync(List<string> codes, string? token)
    {
        var res = await PostAsync<PlayTabMetadataResponse>("/api/client/metadata/playtab", new { codes }, token, 60);
        return res ?? new PlayTabMetadataResponse();
    }

    public async Task<List<ChooseKeepMetaCard>> ResolveChooseKeepAsync(List<ChooseKeepMetaQuery> files, string? token)
    {
        var res = await PostAsync<ChooseKeepMetaResponse>("/api/client/metadata/choosekeep", new { files }, token, 90);
        return res?.Cards ?? new List<ChooseKeepMetaCard>();
    }

    public async Task<Dictionary<string, int>> GetPlayHistoryCountsAsync(List<string> names, string? token)
    {
        var res = await PostAsync<PlayHistoryCountsResponse>("/api/client/metadata/playhistory", new { names }, token, 30);
        var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (res?.Counts != null)
        {
            foreach (var kv in res.Counts) dict[kv.Key] = kv.Value;
        }
        return dict;
    }

    public async Task<Dictionary<string, string>> GetCoversAsync(string? token)
    {
        var res = await PostAsync<CoversResponse>("/api/client/metadata/covers", new { }, token, 180);
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (res?.Covers != null)
        {
            foreach (var kv in res.Covers)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value)) dict[kv.Key] = kv.Value;
            }
        }
        return dict;
    }

    public async Task<string?> GetSiteCoverAsync(string code, string? token)
    {
        var res = await PostAsync<SiteCoverResponse>("/api/client/metadata/site-cover", new { code }, token, 120);
        return string.IsNullOrWhiteSpace(res?.Cover) ? null : res!.Cover;
    }

    public async Task<RenameTarget> ResolveRenameTargetAsync(string path, string? token)
    {
        if (!HasServer)
            return new RenameTarget { ShouldRename = false, Message = "\t服务器地址未配置" };
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var req = BuildRequest(HttpMethod.Post, "/api/rename/resolve", new { path }, token);
            using var resp = await _http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
                return new RenameTarget { ShouldRename = false, Message = $"\t服务器解析失败 HTTP {(int)resp.StatusCode}" };
            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            var target = JsonConvert.DeserializeObject<RenameTarget>(text);
            return target ?? new RenameTarget { ShouldRename = false, Message = "\t服务器返回空解析结果" };
        }
        catch (Exception ex)
        {
            return new RenameTarget { ShouldRename = false, Message = $"\t服务器解析失败: {ex.Message}" };
        }
    }

    public async Task NotifyRescanAsync(string? token)
    {
        if (!HasServer) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var req = BuildRequest(HttpMethod.Post, "/api/client/notify-rescan", new { }, token);
            using var resp = await _http.SendAsync(req, cts.Token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[client-files] notify rescan error: {ex.Message}");
        }
    }
}

public sealed class ServerSettingsResult
{
    public bool Ok { get; set; }
    public decimal RemoveFolderSizeGB { get; set; } = 0.5m;
    public decimal PlayRecentSizeGB { get; set; } = 0.5m;
    public bool FileControlEnabled { get; set; }
}

public sealed class PlayTabMetadataResponse
{
    public List<PlayTabMetaVideo> Videos { get; set; } = new();
    public Dictionary<string, List<string>> Genres { get; set; } = new();
    public List<string> Actors { get; set; } = new();
    public List<string> Directors { get; set; } = new();
    public List<string> Publishers { get; set; } = new();
}

public sealed class PlayTabMetaVideo
{
    public string Code { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string> Actors { get; set; } = new();
    public string Director { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Cover { get; set; } = "";
}

public sealed class ChooseKeepMetaQuery
{
    public string AvId { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class ChooseKeepMetaResponse
{
    public List<ChooseKeepMetaCard> Cards { get; set; } = new();
}

public sealed class ChooseKeepMetaCard
{
    public string Title { get; set; } = "";
    public string Code { get; set; } = "";
    public string Cover { get; set; } = "";
}

public sealed class PlayHistoryCountsResponse
{
    public Dictionary<string, int> Counts { get; set; } = new();
}

public sealed class CoversResponse
{
    public Dictionary<string, string> Covers { get; set; } = new();
}

public sealed class SiteCoverResponse
{
    public string? Cover { get; set; }
}
