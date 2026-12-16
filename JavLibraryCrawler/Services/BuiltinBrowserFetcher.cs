using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace JavLibraryCrawler.Services;

/// <summary>内置抓取器的一次抓取结果（HTML + 浏览器当前 Cookie/UA）。</summary>
public sealed class BuiltinFetchResult
{
    public string Html { get; set; } = "";
    public Dictionary<string, string>? Cookies { get; set; }
    public string UserAgent { get; set; } = "";
    public string FinalUrl { get; set; } = "";
    public bool ChallengeStillPresent { get; set; }
}

/// <summary>
/// 自建抓取器的浏览器层：不依赖外部引擎 / Docker / Python。
/// 直连 HttpClient 被反爬拦截时，按需拉起本机已安装的 Chrome/Edge/Chromium（无头模式，独立持久 profile），
/// 通过 CDP（WebSocket）导航目标页、等待 Cloudflare 等 JS 挑战自动通过、取回 outerHTML 与 cookies。
/// 浏览器进程按需启动并常驻复用；空闲不退出（可在进程退出时统一清理）。
/// </summary>
public sealed class BuiltinBrowserFetcher
{
    private static readonly object SharedLock = new();
    private static BuiltinBrowserFetcher? _shared;

    public static BuiltinBrowserFetcher GetShared(ILogger logger)
    {
        lock (SharedLock)
        {
            _shared ??= new BuiltinBrowserFetcher(logger);
            _shared._logger = logger;
            return _shared;
        }
    }

    private ILogger _logger;

    private readonly SemaphoreSlim _gate;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _hostChallengeUntil =
        new(StringComparer.OrdinalIgnoreCase);
    private const int ChallengeCooldownSeconds = 120;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly object _procLock = new();
    private Process? _process;
    private string? _browserPath;
    private int _port;
    private string _profileDir = "";
    private string? _lastError;
    private bool _exitHookInstalled;

    private BuiltinBrowserFetcher(ILogger logger)
    {
        _logger = logger;
        _gate = new SemaphoreSlim(Math.Max(1, CrawlerSetting.BuiltinBrowserConcurrency));
    }

    /// <summary>探测本机可用的 Chromium 内核浏览器。</summary>
    public static string? ResolveBrowserPath()
    {
        var configured = (CrawlerSetting.BuiltinBrowserPath ?? "").Trim();
        if (configured.Length > 0)
        {
            if (configured == "~" || configured.StartsWith("~/"))
                configured = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), configured.TrimStart('~', '/'));
            return File.Exists(configured) ? configured : null;
        }

        var env = Environment.GetEnvironmentVariable("HOMEAV_CRAWLER_BROWSER");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env.Trim())) return env.Trim();

        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var root in new[] { pf, pf86, local })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                candidates.Add(Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe"));
                candidates.Add(Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe"));
                candidates.Add(Path.Combine(root, "Chromium", "Application", "chrome.exe"));
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var app in new[]
                     {
                         "Google Chrome", "Microsoft Edge", "Chromium", "Brave Browser", "115Browser"
                     })
            {
                candidates.Add($"/Applications/{app}.app/Contents/MacOS/{app}");
                candidates.Add(Path.Combine(home, "Applications", $"{app}.app", "Contents", "MacOS", app));
            }
            // 115Browser 的二进制名可能不同，扫描目录兜底
            candidates.Add("/Applications/115Browser.app/Contents/MacOS/115Browser");
            candidates.Add("/Applications/115Browser.app/Contents/MacOS/115Chrome");
        }
        else
        {
            foreach (var name in new[] { "google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "microsoft-edge", "microsoft-edge-stable" })
            {
                var found = FindOnPath(name);
                if (!string.IsNullOrEmpty(found)) candidates.Add(found);
            }
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Path.Combine(dir.Trim(), name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private static string DefaultProfileDir()
    {
        var configured = (CrawlerSetting.BuiltinBrowserProfileDir ?? "").Trim();
        if (configured.Length > 0) return configured;
        var dataDir = Environment.GetEnvironmentVariable("HOMEAV_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir))
            dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeAvServer");
        return Path.Combine(dataDir, "browser-profile");
    }

    private static int PickFreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    private async Task<bool> IsDebugEndpointUpAsync(int port, int timeoutMs = 800)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var resp = await _http.GetAsync($"http://127.0.0.1:{port}/json/version", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private async Task EnsureBrowserAsync(ILogger logger, CancellationToken ct)
    {
        // 启动/重启浏览器串行化，避免并发抓取同时走 Stop + Start 导致端口竞争（Connection refused）
        await _startGate.WaitAsync(ct);
        try
        {
            await EnsureBrowserAsyncCore(logger, ct);
        }
        finally
        {
            _startGate.Release();
        }
    }

    private async Task EnsureBrowserAsyncCore(ILogger logger, CancellationToken ct)
    {
        lock (_procLock)
        {
            if (_process is { HasExited: false } && _port > 0) return;
        }

        // 清理已退出的旧进程
        StopBrowserProcess();

        var path = ResolveBrowserPath();
        if (path == null)
            throw new InvalidOperationException(
                "未找到可用的 Chrome/Edge/Chromium 浏览器。请安装 Chrome 或 Edge，或在「配置中心 → 抓取」填写浏览器路径。");

        _profileDir = DefaultProfileDir();
        Directory.CreateDirectory(_profileDir);
        _port = PickFreePort();
        var args = new List<string>
        {
            $"--remote-debugging-port={_port}",
            $"--user-data-dir={_profileDir}",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-background-networking",
            "--disable-sync",
            "--disable-translate",
            "--disable-default-apps",
            "--disable-features=Translate,BackForwardCache,MediaRouter,OptimizationHints",
            "--disable-dev-shm-usage",
            "--disable-gpu",
            "--window-size=1366,900",
            "--lang=zh-CN",
            "--disable-blink-features=AutomationControlled",
            "about:blank"
        };
        if (CrawlerSetting.BuiltinBrowserHeadless) args.Insert(0, "--headless=new");
        else args.InsertRange(0, new[] { "--window-position=-10000,-10000", "--window-size=800,600" });

        var psi = new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stderr = new Queue<string>();
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stderr)
            {
                stderr.Enqueue(e.Data);
                while (stderr.Count > 30) stderr.Dequeue();
            }
        };
        proc.OutputDataReceived += (_, _) => { };
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        lock (_procLock)
        {
            _process = proc;
            _browserPath = path;
        }
        InstallExitHook();

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (proc.HasExited)
            {
                string tail;
                lock (stderr) tail = string.Join("\n", stderr);
                _lastError = $"浏览器进程提前退出（exit {proc.ExitCode}）：{tail}";
                throw new InvalidOperationException(_lastError);
            }
            if (await IsDebugEndpointUpAsync(_port))
            {
                logger.LogInformation("内置抓取浏览器已启动：{Path}（CDP 127.0.0.1:{Port}，profile={Profile}）", path, _port, _profileDir);
                _lastError = null;
                return;
            }
            await Task.Delay(300, ct);
        }

        StopBrowserProcess();
        _lastError = "浏览器 CDP 调试端口启动超时";
        throw new InvalidOperationException(_lastError);
    }

    private void InstallExitHook()
    {
        if (_exitHookInstalled) return;
        _exitHookInstalled = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => StopBrowserProcess();
    }

    private void StopBrowserProcess()
    {
        Process? p;
        lock (_procLock)
        {
            p = _process;
            _process = null;
            _port = 0;
        }
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
            }
        }
        catch { /* 忽略 */ }
        finally { p.Dispose(); }
    }

    /// <summary>抓取目标 URL：必要时启动无头浏览器，打开新标签页等待挑战通过后取 HTML + Cookie。</summary>
    public async Task<BuiltinFetchResult> FetchAsync(string url, CancellationToken ct = default)
    {
        string host = "";
        DateTime cooldownUntil;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) host = uri.Host;
        if (host.Length > 0 && _hostChallengeUntil.TryGetValue(host, out cooldownUntil))
        {
            if (cooldownUntil > DateTime.UtcNow)
            {
                var remain = Math.Max(1, (int)Math.Ceiling((cooldownUntil - DateTime.UtcNow).TotalSeconds));
                throw new InvalidOperationException($"站点 {host} 刚返回 Cloudflare 挑战页，冷却中（{remain}s 内不再重试）");
            }
            _hostChallengeUntil.TryRemove(host, out _);
        }

        await _gate.WaitAsync(ct);
        try
        {
            await EnsureBrowserAsync(_logger, ct);
            var result = await FetchWithBrowserAsync(url, ct);
            if (result.ChallengeStillPresent && host.Length > 0)
            {
                _hostChallengeUntil[host] = DateTime.UtcNow.AddSeconds(ChallengeCooldownSeconds);
                _logger.LogWarning("站点 {Host} 返回 Cloudflare 挑战页，进入 {Seconds}s 冷却", host, ChallengeCooldownSeconds);
            }
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _logger.LogWarning(ex, "内置浏览器抓取失败：{Url}", url);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<BuiltinFetchResult> FetchWithBrowserAsync(string url, CancellationToken ct)
    {
        var (targetId, wsUrl) = await CreateTargetAsync(ct);
        try
        {
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            await ws.ConnectAsync(new Uri(wsUrl), ct);

            var nextId = 1;
            await CdpAsync(ws, "Page.enable", new JObject(), nextId++, ct);
            await CdpAsync(ws, "Network.enable", new JObject(), nextId++, ct);
            await CdpAsync(ws, "Runtime.enable", new JObject(), nextId++, ct);
            // 基础反自动化检测脚本（在页面脚本执行前注入）：navigator.webdriver / 语言 / 插件等
            const string stealthJs = @"(() => {
  try {
    Object.defineProperty(navigator, 'webdriver', { get: () => undefined });
    Object.defineProperty(navigator, 'languages', { get: () => ['zh-CN', 'zh', 'en'] });
    Object.defineProperty(navigator, 'plugins', { get: () => [1, 2, 3, 4, 5] });
    if (!window.chrome) window.chrome = { runtime: {} };
  } catch (e) {}
})();";
            await CdpAsync(ws, "Page.addScriptToEvaluateOnNewDocument", new JObject { ["source"] = stealthJs }, nextId++, ct);
            // 新 headless 的默认 UA 带 HeadlessChrome 标记，容易被反爬识别；统一覆写为普通 Chrome UA
            var rawUa = await EvalAsync(ws, "navigator.userAgent", ct) ?? "";
            if (rawUa.Contains("HeadlessChrome", StringComparison.OrdinalIgnoreCase))
            {
                var cleanUa = rawUa.Replace("HeadlessChrome/", "Chrome/", StringComparison.OrdinalIgnoreCase);
                await CdpAsync(ws, "Network.setUserAgentOverride", new JObject
                {
                    ["userAgent"] = cleanUa,
                    ["acceptLanguage"] = "zh-CN,zh;q=0.9,en;q=0.8",
                    ["platform"] = OperatingSystem.IsMacOS() ? "MacIntel" : (OperatingSystem.IsWindows() ? "Win32" : "Linux x86_64")
                }, nextId++, ct);
            }
            var nav = await CdpAsync(ws, "Page.navigate", new JObject { ["url"] = url }, nextId++, ct);
            var navErr = nav?["errorText"]?.ToString();
            if (!string.IsNullOrEmpty(navErr))
                throw new InvalidOperationException($"浏览器导航失败：{navErr}（{url}）");

            var timeout = TimeSpan.FromSeconds(Math.Max(10, CrawlerSetting.BuiltinBrowserTimeoutSeconds));
            var deadline = DateTime.UtcNow + timeout;
            var lastHtml = "";
            var lastHref = url;
            var challenge = true;

            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500, ct);
                var stateRaw = await EvalAsync(ws, "JSON.stringify({ready:document.readyState,title:document.title,href:location.href,len:(document.documentElement?document.documentElement.outerHTML.length:0)})", ct);
                JObject? st = null;
                try { if (!string.IsNullOrEmpty(stateRaw)) st = JObject.Parse(stateRaw); } catch { }
                var ready = st?["ready"]?.ToString() ?? "";
                var len = st?["len"]?.Value<int>() ?? 0;
                lastHref = st?["href"]?.ToString() ?? lastHref;
                if (ready != "complete" || len < 120) continue;

                lastHtml = await EvalAsync(ws, "document.documentElement?document.documentElement.outerHTML:''", ct) ?? "";
                if (lastHtml.Length == 0) continue;
                challenge = IsLikelyChallenge(lastHtml);
                if (!challenge)
                {
                    // 稍微等网络空闲，避免拿到达成挑战前的中间页
                    await Task.Delay(400, ct);
                    var settled = await EvalAsync(ws, "document.documentElement?document.documentElement.outerHTML:''", ct);
                    if (!string.IsNullOrEmpty(settled) && settled.Length >= lastHtml.Length / 2)
                        lastHtml = settled;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(lastHtml))
            {
                lastHtml = await EvalAsync(ws, "document.documentElement?document.documentElement.outerHTML:''", ct) ?? "";
            }
            if (string.IsNullOrWhiteSpace(lastHtml))
                throw new InvalidOperationException($"浏览器未取到页面内容（{url}）");

            var ua = await EvalAsync(ws, "navigator.userAgent", ct) ?? "";
            var cookies = await GetAllCookiesAsync(ws, new Uri(url), ct);

            return new BuiltinFetchResult
            {
                Html = lastHtml,
                Cookies = cookies,
                UserAgent = ua,
                FinalUrl = lastHref,
                ChallengeStillPresent = challenge && IsLikelyChallenge(lastHtml)
            };
        }
        finally
        {
            await CloseTargetAsync(targetId);
        }
    }

    public static bool IsLikelyChallenge(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return true;
        var s = html.Length > 20000 ? html[..20000] : html;
        string[] markers =
        {
            "Just a moment...",
            "Checking your browser",
            "cf-browser-verification",
            "/cdn-cgi/challenge-platform",
            "cf-chl",
            "Attention Required! | Cloudflare",
            "Verifying you are human",
            "Enable JavaScript and cookies to continue",
            "<title>Just a moment</title>",
            "请稍候",
            "正在验证",
            "检查站",
            "cf-challenge"
        };
        return markers.Any(m => s.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(string TargetId, string WsUrl)> CreateTargetAsync(CancellationToken ct)
    {
        var baseUrl = $"http://127.0.0.1:{_port}";
        HttpResponseMessage? resp = null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, $"{baseUrl}/json/new?about:blank");
            resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                resp.Dispose();
                resp = await _http.GetAsync($"{baseUrl}/json/new?about:blank", ct);
            }
            var body = await resp.Content.ReadAsStringAsync(ct);
            var obj = JObject.Parse(body);
            var id = obj["id"]?.ToString();
            var ws = obj["webSocketDebuggerUrl"]?.ToString();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(ws))
                throw new InvalidOperationException("创建浏览器标签页失败（未返回 webSocketDebuggerUrl）");
            return (id, ws);
        }
        finally
        {
            resp?.Dispose();
        }
    }

    private async Task CloseTargetAsync(string targetId)
    {
        try
        {
            if (_port <= 0 || string.IsNullOrEmpty(targetId)) return;
            using var cts = new CancellationTokenSource(2000);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/json/close/{targetId}");
            using var resp = await _http.SendAsync(req, cts.Token);
        }
        catch { /* 忽略 */ }
    }

    private async Task<Dictionary<string, string>?> GetAllCookiesAsync(ClientWebSocket ws, Uri target, CancellationToken ct)
    {
        var res = await CdpAsync(ws, "Network.getAllCookies", new JObject(), NextRandomId(), ct);
        var arr = res?["cookies"] as JArray;
        if (arr == null) return null;
        var host = target.Host;
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in arr)
        {
            var domain = (c["domain"]?.ToString() ?? "").Trim().TrimStart('.');
            if (domain.Length == 0) continue;
            if (!string.Equals(host, domain, StringComparison.OrdinalIgnoreCase) &&
                !host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
                continue;
            var name = c["name"]?.ToString() ?? "";
            var value = c["value"]?.ToString() ?? "";
            if (name.Length > 0) dict[name] = value;
        }
        return dict.Count > 0 ? dict : null;
    }

    private static int _idSeed = 1000;
    private static int NextRandomId() => Interlocked.Increment(ref _idSeed);

    private static async Task<string?> EvalAsync(ClientWebSocket ws, string expression, CancellationToken ct)
    {
        var res = await CdpAsync(ws, "Runtime.evaluate", new JObject
        {
            ["expression"] = expression,
            ["returnByValue"] = true
        }, NextRandomId(), ct);
        return res?["result"]?["value"]?.ToString();
    }

    private static async Task<JObject?> CdpAsync(ClientWebSocket ws, string method, JObject parameters, int id, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeoutCts.Token;
        var msg = new JObject
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters
        };
        var payload = Encoding.UTF8.GetBytes(msg.ToString());
        await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, token);

        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult recv;
            do
            {
                recv = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                if (recv.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(buffer, 0, recv.Count);
            } while (!recv.EndOfMessage);

            if (ms.Length == 0) continue;
            JObject? obj;
            try { obj = JObject.Parse(Encoding.UTF8.GetString(ms.ToArray())); }
            catch { continue; }
            if (obj["id"]?.Value<int>() == id)
            {
                // 返回 result 对象（如 Runtime.evaluate 的 {result:{value}}，Page.navigate 的 {frameId,...}）
                return obj["result"] as JObject ?? obj;
            }
        }
    }

    /// <summary>健康状态（不主动启动浏览器；已启动则报告 running/port）。</summary>
    public Task<object> GetHealthAsync()
    {
        var path = ResolveBrowserPath();
        var running = false;
        int port;
        string? lastError;
        lock (_procLock)
        {
            running = _process is { HasExited: false };
            port = _port;
            lastError = _lastError;
        }
        return Task.FromResult<object>(new
        {
            mode = CrawlerSetting.FetchMode.ToString().ToLowerInvariant(),
            available = path != null,
            browserPath = path ?? "",
            configuredPath = CrawlerSetting.BuiltinBrowserPath ?? "",
            headless = CrawlerSetting.BuiltinBrowserHeadless,
            running,
            port,
            profileDir = _profileDir.Length > 0 ? _profileDir : DefaultProfileDir(),
            lastError = lastError ?? ""
        });
    }

    /// <summary>强制检测：启动（或复用）浏览器并返回健康状态；失败返回 lastError 而不抛异常。</summary>
    public async Task<object> EnsureStartedAsync(CancellationToken ct = default)
    {
        try
        {
            await EnsureBrowserAsync(_logger, ct);
            return await GetHealthAsync();
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            return new
            {
                mode = CrawlerSetting.FetchMode.ToString().ToLowerInvariant(),
                available = ResolveBrowserPath() != null,
                browserPath = ResolveBrowserPath() ?? "",
                headless = CrawlerSetting.BuiltinBrowserHeadless,
                running = false,
                port = 0,
                profileDir = DefaultProfileDir(),
                lastError = ex.Message
            };
        }
    }
}
