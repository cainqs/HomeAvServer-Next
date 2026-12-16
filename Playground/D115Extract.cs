using System.Net.WebSockets;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Playground;

/// <summary>
/// 一次性工具：通过 Chrome DevTools Protocol(CDP) 从 115Chrome 读取 115 网盘的登录 Cookie，
/// 拼成 "name=value; ..." 串写回文件。适用于 Chromium 系列浏览器(115Chrome 是 Chromium 125)。
///
/// 用法(Playground 启动参数 "d115")：
///   dotnet run --project Playground -- d115
/// 前置：115chrome 已用 `--remote-debugging-port=9300` 启动并已打开 115.com 页面。
/// 产物：%TEMP%\d115\cookies.txt（Cookie 串）+ ua.txt（User-Agent）
/// </summary>
public static class D115Extract
{
    public static async Task RunAsync(string[] args)
    {
        var port = args.Length > 1 && int.TryParse(args[1], out var p) ? p : 9300;
        var outDir = Path.Combine(Path.GetTempPath(), "d115");
        Directory.CreateDirectory(outDir);

        var cookieStr = await Fetch115CookiesAsync(port);
        if (string.IsNullOrWhiteSpace(cookieStr))
        {
            Console.WriteLine("未取到 115 相关 Cookie。请确认浏览器已登录并停留/打开过 115.com 页面。");
            return;
        }

        var outFile = Path.Combine(outDir, "cookies.txt");
        await File.WriteAllTextAsync(outFile, cookieStr, Encoding.UTF8);
        Console.WriteLine($"Cookie 已写入: {outFile}");
        Console.WriteLine($"共 {cookieStr.Split(';', StringSplitOptions.RemoveEmptyEntries).Length} 项");
    }

    private static async Task<string?> Fetch115CookiesAsync(int port)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        // 轮询等待 /json/list 就绪
        JArray? targets = null;
        for (var i = 0; i < 60; i++)
        {
            try
            {
                var list = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list");
                targets = JArray.Parse(list);
                if (targets.Any(t => t["type"]?.ToString() == "page"))
                {
                    break;
                }
            }
            catch { /* 浏览器还没起来 */ }
            await Task.Delay(500);
        }

        var page = targets?.FirstOrDefault(t => t["type"]?.ToString() == "page");
        var wsUrl = page?["webSocketDebuggerUrl"]?.ToString();
        if (string.IsNullOrEmpty(wsUrl))
        {
            Console.WriteLine("未能找到可用的页面 target (webSocketDebuggerUrl)。");
            return null;
        }

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(wsUrl), CancellationToken.None);

        // 读取 UA（用于后续 API 请求头）
        var eval = await CdpAsync(ws, "Runtime.evaluate", JObject.Parse("{\"expression\":\"navigator.userAgent\"}"), 1);
        var ua = eval?["result"]?["result"]?["value"]?.ToString();
        if (!string.IsNullOrEmpty(ua))
        {
            await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "d115", "ua.txt"), ua, Encoding.UTF8);
        }

        // 用 Network.enable 拿全量 cookie，再按 115.com 过滤
        await CdpAsync(ws, "Network.enable", new JObject(), 2);
        var domains = new[] { "https://www.115.com/", "https://passport.115.com/", "https://115.com/", "https://web.115.com/" };
        var getCookies = await CdpAsync(ws, "Network.getCookies",
            new JObject { ["urls"] = new JArray(domains) }, 3);

        var cookies = getCookies?["cookies"] as JArray;
        if (cookies == null || cookies.Count == 0)
        {
            Console.WriteLine("Network.getCookies 未返回 115 相关 Cookie。");
            return null;
        }

        var parts = cookies
            .Select(c => $"{c["name"]}={c["value"]}")
            .Where(s => s.Split('=').Length >= 2)
            .ToArray();
        return string.Join("; ", parts);
    }

    /// <summary>发一条 CDP 消息，等待同 id 的响应返回。返回 data.result。</summary>
    private static async Task<JObject?> CdpAsync(ClientWebSocket ws, string method, JObject? parameters, int id)
    {
        var msg = new JObject
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters ?? new JObject(),
        };
        var payload = Encoding.UTF8.GetBytes(msg.ToString());
        await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, CancellationToken.None);

        var buffer = new byte[1024 * 1024];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                ms.Write(buffer, 0, res.Count);
            } while (!res.EndOfMessage);

            var text = Encoding.UTF8.GetString(ms.ToArray());
            var obj = JObject.Parse(text);
            var rid = obj["id"]?.Value<int>();
            if (rid == id)
            {
                return obj["result"] as JObject;
            }
        }
    }
}