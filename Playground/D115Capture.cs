using System.Net.WebSockets;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Playground;

/// <summary>
/// 一次性工具：CDP 抓取 115 网盘页面真实发出的网络请求（尤其 webapi.115.com 的文件列表 / 离线任务），
/// 打印 method、url、请求头、POST body。用于逆向出当前签名/参数后，在服务里复刻。
///
/// 用法: dotnet run --project Playground -- d115cap 9300 [秒数]
/// </summary>
public static class D115Capture
{
    public static async Task RunAsync(string[] args)
    {
        var port = args.Length > 1 && int.TryParse(args[1], out var p) ? p : 9300;
        var seconds = args.Length > 2 && int.TryParse(args[2], out var s) ? s : 12;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        JArray? targets = null;
        for (var i = 0; i < 60; i++)
        {
            try
            {
                var list = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list");
                targets = JArray.Parse(list);
                if (targets.Any(t => t["type"]?.ToString() == "page")) break;
            }
            catch { }
            await Task.Delay(500);
        }

        // 优先选 115 网盘文件页；否则第一个 page
        var page = targets?.FirstOrDefault(t => t["type"]?.ToString() == "page" && (t["url"]?.ToString() ?? "").Contains("wangpan"))
                   ?? targets?.FirstOrDefault(t => t["type"]?.ToString() == "page");
        var wsUrl = page?["webSocketDebuggerUrl"]?.ToString();
        if (string.IsNullOrEmpty(wsUrl)) { Console.WriteLine("no page"); return; }
        Console.WriteLine("target: " + (page?["url"]?.ToString() ?? ""));

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(wsUrl), CancellationToken.None);

        await Send(ws, "Network.enable", new JObject(), 100);
        await Send(ws, "Page.enable", new JObject(), 101);
        await Send(ws, "Page.reload", new JObject(), 102);

        var buffer = new byte[1024 * 2048];
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            try { do { res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None); ms.Write(buffer, 0, res.Count); } while (!res.EndOfMessage); }
            catch { break; }

            var text = Encoding.UTF8.GetString(ms.ToArray());
            JObject obj;
            try { obj = JObject.Parse(text); } catch { continue; }

            var method = obj["method"]?.ToString();
            if (method != "Network.requestWillBeSent") continue;
            var req = obj["params"]?["request"];
            var url = (req?["url"]?.ToString() ?? "");
            if (url.Contains("webapi.115.com") || url.Contains("web-api.115.com") || url.Contains("/files/") || url.Contains("lixian") || url.Contains("offline"))
            {
                Console.WriteLine($"\n### {req?["method"]} {url}");
                var head = req?["headers"];
                if (head != null)
                    foreach (var kv in head.ToObject<Dictionary<string, object?>>() ?? new())
                        Console.WriteLine($"   {kv.Key}: {kv.Value}");
                var pd = req?["postData"]?.ToString();
                if (!string.IsNullOrEmpty(pd))
                    Console.WriteLine($"  POSTDATA: {Truncate(pd)}");
            }
        }
        Console.WriteLine("\n=== capture done ===");
    }

    private static string Truncate(string s, int max = 2000) => s.Length <= max ? s : s[..max] + "...";

    private static async Task Send(ClientWebSocket ws, string method, JObject? parameters, int id)
    {
        var msg = new JObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JObject() };
        var payload = Encoding.UTF8.GetBytes(msg.ToString());
        await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, CancellationToken.None);
    }
}