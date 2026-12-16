using Managers.Settings;
using Newtonsoft.Json;
using System.Text;

namespace Managers;

/// <summary>
/// Manages OpenClash/Clash VPN proxy operations via REST API.
/// </summary>
public static class OpenClashManager
{
    private static readonly Lazy<HttpClient> _client = new(() =>
    {
        var client = new HttpClient
        {
            BaseAddress = new Uri(AppSetting.OpenClashUrl),
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {AppSetting.OpenClashToken}");
        return client;
    });

    private static HttpClient GetClient() => _client.Value;

    /// <summary>
    /// 从分组节点列表中解析实际 DIRECT 节点（名称精确匹配）与最快节点（名称含关键字）。
    /// 统一 ManagementApi / Main.OpenClash 三处同模板循环（§2.2）。
    /// 循环内对 directNode 的自我赋值是等价的（name == directNode 时赋值同值），故直接对比配置值。
    /// </summary>
    public static (string Direct, string Fast) ResolveDirectAndFastNodes(ClashProxyGroup group)
    {
        var direct = AppSetting.OpenClashDirectNode;
        var fast = "";
        foreach (var name in group.All)
        {
            if (name == AppSetting.OpenClashDirectNode)
                direct = name;
            else if (name.Contains(AppSetting.OpenClashFastNodeKeyword))
                fast = name;
        }
        return (direct, fast);
    }

    /// <summary>
    /// Fetches all proxy groups and their nodes from the Clash API.
    /// </summary>
    public static async Task<Dictionary<string, ClashProxyGroup>> GetProxiesAsync()
    {
        try
        {
            var client = GetClient();
            var response = await client.GetAsync("/proxies");
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync();
            var result = JsonConvert.DeserializeObject<ClashProxiesResponse>(json);
            return result?.Proxies ?? new Dictionary<string, ClashProxyGroup>();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GetProxiesAsync error: {ex.Message}");
            return new Dictionary<string, ClashProxyGroup>();
        }
    }

    /// <summary>
    /// Switches the active proxy in a selector group.
    /// </summary>
    /// <param name="groupName">The proxy group name (e.g., "🐟 漏网之鱼")</param>
    /// <param name="proxyName">The proxy node name to switch to</param>
    /// <returns>True if successful</returns>
    public static async Task<bool> SwitchProxyAsync(string groupName, string proxyName)
    {
        try
        {
            var client = GetClient();
            var encodedGroup = Uri.EscapeDataString(groupName);
            var body = JsonConvert.SerializeObject(new { name = proxyName });
            var content = new StringContent(body, Encoding.UTF8, "application/json");
            var url = $"/proxies/{encodedGroup}";
            var response = await client.PutAsync(url, content);

            if (!response.IsSuccessStatusCode)
            {
                var responseBody = await response.Content.ReadAsStringAsync();
                Console.WriteLine($"SwitchProxyAsync failed: {response.StatusCode} — {url}");
                Console.WriteLine($"  Body sent: {body}");
                Console.WriteLine($"  Response: {responseBody}");
            }

            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"SwitchProxyAsync error: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Tests the latency of a specific proxy node.
    /// </summary>
    /// <param name="proxyName">The proxy node name</param>
    /// <param name="timeout">Timeout in milliseconds (default 3000)</param>
    /// <returns>Delay in milliseconds, or -1 on error/timeout</returns>
    public static async Task<int> TestDelayAsync(string proxyName, int timeout = 3000)
    {
        try
        {
            var client = GetClient();
            var encodedName = Uri.EscapeDataString(proxyName);
            var response = await client.GetAsync($"/proxies/{encodedName}/delay?timeout={timeout}");
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync();
            var result = JsonConvert.DeserializeObject<ClashDelayResult>(json);
            return result?.Delay ?? -1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"TestDelayAsync error for '{proxyName}': {ex.Message}");
            return -1;
        }
    }
}

// ─── Model Classes ──────────────────────────────────────────────

public class ClashProxiesResponse
{
    [JsonProperty("proxies")]
    public Dictionary<string, ClashProxyGroup> Proxies { get; set; } = new();
}

public class ClashProxyGroup
{
    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;

    [JsonProperty("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>Currently selected proxy name (only for Selector/URLTest/Fallback groups)</summary>
    [JsonProperty("now")]
    public string Now { get; set; } = string.Empty;

    /// <summary>All available proxy names in this group</summary>
    [JsonProperty("all")]
    public List<string> All { get; set; } = new();

    [JsonProperty("history")]
    public List<ClashDelayHistory> History { get; set; } = new();

    /// <summary>Whether this is a group that can be switched (Selector, URLTest, Fallback, LoadBalance)</summary>
    [JsonIgnore]
    public bool IsSwitchable =>
        Type is "Selector" or "URLTest" or "Fallback" or "LoadBalance";

    /// <summary>Whether this is a terminal proxy node (not a group)</summary>
    [JsonIgnore]
    public bool IsProxyNode =>
        !IsSwitchable && Type is not "Direct" and not "Reject";
}

public class ClashDelayHistory
{
    [JsonProperty("time")]
    public string Time { get; set; } = string.Empty;

    [JsonProperty("delay")]
    public int Delay { get; set; }
}

public class ClashDelayResult
{
    [JsonProperty("delay")]
    public int Delay { get; set; }
}
