using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JavLibraryCrawler.Services;

public class ProxySwitchService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ProxySwitchService> _logger;

    private static string BaseUrl => CrawlerSetting.ProxyBaseUrl;
    private static string ProxyGroupName => CrawlerSetting.ProxyGroupName;
    private static string AuthorizationHeader =>
        string.IsNullOrEmpty(CrawlerSetting.ProxyToken) ? "" : $"Bearer {CrawlerSetting.ProxyToken}";

    public ProxySwitchService(IHttpClientFactory httpClientFactory, ILogger<ProxySwitchService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public class SwitchResult
    {
        public bool Success { get; set; }
        public string? Error { get; set; }
        public string CurrentMode { get; set; } = "";
    }

    public class ProxyNode
    {
        public string Name { get; set; } = "";
        public bool Alive { get; set; }
        public int Delay { get; set; }
        public string Type { get; set; } = "";
    }

    public class ProxyGroupStatus
    {
        public string Name { get; set; } = "";
        public string Now { get; set; } = "";
        public string Type { get; set; } = "";
        public bool Alive { get; set; }
        public List<ProxyNode> Proxies { get; set; } = new();
    }

    public class ProxyStatusResult
    {
        public bool Success { get; set; }
        public string? Error { get; set; }
        public List<ProxyGroupStatus> Groups { get; set; } = new();
    }

    public async Task<SwitchResult> SwitchProxyGroupAsync(string mode)
    {
        if (mode != "DIRECT" && mode != "⚡ 最快线路")
        {
            return new SwitchResult
            {
                Success = false,
                Error = "Invalid mode. Must be 'DIRECT' or '⚡ 最快线路'"
            };
        }

        try
        {
            var client = _httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.Add("Authorization", AuthorizationHeader);
            client.Timeout = TimeSpan.FromSeconds(10);

            var encodedGroupName = Uri.EscapeDataString(ProxyGroupName);
            var url = $"{BaseUrl}/proxies/{encodedGroupName}";

            var requestBody = new { name = mode };
            var response = await client.PutAsJsonAsync(url, requestBody);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Successfully switched proxy group to {Mode}", mode);
                return new SwitchResult
                {
                    Success = true,
                    CurrentMode = mode
                };
            }
            else
            {
                var errorContent = await response.Content.ReadAsStringAsync();
                _logger.LogWarning("Failed to switch proxy group: {StatusCode}, {Error}",
                    response.StatusCode, errorContent);
                return new SwitchResult
                {
                    Success = false,
                    Error = $"HTTP {(int)response.StatusCode}: {errorContent}"
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error switching proxy group to {Mode}", mode);
            return new SwitchResult
            {
                Success = false,
                Error = ex.Message
            };
        }
    }

    public async Task<ProxyStatusResult> GetProxyStatusAsync()
    {
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.Add("Authorization", AuthorizationHeader);
            client.Timeout = TimeSpan.FromSeconds(10);

            var response = await client.GetAsync($"{BaseUrl}/proxies");
            if (!response.IsSuccessStatusCode)
            {
                return new ProxyStatusResult
                {
                    Success = false,
                    Error = $"HTTP {(int)response.StatusCode}"
                };
            }

            var json = await response.Content.ReadAsStringAsync();
            var doc = JsonDocument.Parse(json);
            var proxies = doc.RootElement.GetProperty("proxies");

            var result = new ProxyStatusResult { Success = true };

            foreach (var prop in proxies.EnumerateObject())
            {
                var group = prop.Value;
                var node = new ProxyGroupStatus
                {
                    Name = prop.Name,
                    Now = group.TryGetProperty("now", out var now) ? now.GetString() ?? "" : "",
                    Type = group.TryGetProperty("type", out var type) ? type.GetString() ?? "" : "",
                    Alive = group.TryGetProperty("alive", out var alive) && alive.GetBoolean()
                };

                if (group.TryGetProperty("all", out var allElem) && allElem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in allElem.EnumerateArray())
                    {
                        var name = item.GetString() ?? "";
                        var delay = GetNodeDelay(group, name);
                        node.Proxies.Add(new ProxyNode
                        {
                            Name = name,
                            Alive = delay > 0,
                            Delay = delay
                        });
                    }
                }

                result.Groups.Add(node);
            }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting proxy status");
            return new ProxyStatusResult
            {
                Success = false,
                Error = ex.Message
            };
        }
    }

    private int GetNodeDelay(JsonElement group, string nodeName)
    {
        if (group.TryGetProperty("providers", out var providers))
        {
            foreach (var provider in providers.EnumerateObject())
            {
                if (provider.Value.TryGetProperty("proxies", out var proxies))
                {
                    foreach (var proxy in proxies.EnumerateArray())
                    {
                        if (proxy.TryGetProperty("name", out var name) && name.GetString() == nodeName)
                        {
                            if (proxy.TryGetProperty("history", out var history) && history.ValueKind == JsonValueKind.Array)
                            {
                                var lastItem = history.EnumerateArray().LastOrDefault();
                                if (lastItem.ValueKind == JsonValueKind.Object && lastItem.TryGetProperty("delay", out var delay))
                                {
                                    return delay.GetInt32();
                                }
                            }
                        }
                    }
                }
            }
        }
        return 0;
    }
}
