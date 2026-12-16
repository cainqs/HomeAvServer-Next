using Managers.Helper;
using Managers.Settings;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 115 会话保鲜（随 HomeAvServer/AvPlayer/*.cs 双端编入 WinForms 与 Headless）。
/// 2026-12-03 起该服务**不再被任何宿主启动**：115 登录态获取已集中到 Mac 引擎（按需经 CDP 直读），
/// Windows 停用 CDP 115。此处保留实现备用（若日后 Mac headless 需要周期保鲜，可在其 Program 拉起）：
/// 周期（默认 30 分钟）确保「主 profile」的 115Chrome 带 --remote-debugging-port 运行，
/// 用 CDP 读出 115 登录 Cookie + UA（即你真实登录的浏览器登录态），对 webapi.115.com 做一次保活校验，
/// 校验通过后把会话写入共享 Redis（d115:cookie / d115:useragent，TTL 2h）。
/// 登录过期只告警一次、不做自动重登；任何单轮异常都隔离，不拖垮宿主进程。
/// </summary>
public static class D115SessionRefreshService
{
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static bool _disabled;        // 硬失败（Chrome 缺失）后永久停
    private static bool _authFailReported; // 每个失效周期只告警一次

    public static async Task Run(CancellationToken ct)
    {
        // 首轮尽快执行（5s），让「未登录提示」/首个 Redis 写入尽早发生
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var msg = await RunOneRoundAsync(ct);
                if (!string.IsNullOrEmpty(msg)) Log.Debug($"[D115Refresh] {msg}");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Debug($"[D115Refresh] 本轮异常（已隔离）: {ex.Message}");
            }

            var interval = TimeSpan.FromMinutes(Math.Max(1, D115Setting.RefreshIntervalMinutes));
            try
            {
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>执行一轮「抓取 + 保活校验 + 写 Redis」，返回对人类可读的结果消息（空串 = 无事可记）。
    /// 2026-12-03 起不再被任何宿主调用（含 WinForms 手动「重新抓取」已随面板改造移除）；保留给未来若在
    /// 其它宿主（如 Mac headless）挂周期保鲜/手动触发时使用。</summary>
    internal static async Task<string> RunOneRoundAsync(CancellationToken ct)
    {
        if (_disabled) return "已禁用：115Chrome 未安装/未配置";
        var port = D115Setting.Port;

        // 1. 确保主 profile 的 115Chrome 带调试端口就绪（用真实登录态，不建独立 profile）
        var (ready, reason) = await EnsureBrowserAsync(port, ct);
        if (!ready) return reason;

        // 2. 读会话
        string cookie;
        string ua;
        try
        {
            (cookie, ua) = await D115Service.ReadSessionFromBrowserAsync(port, ct);
        }
        catch (Exception ex)
        {
            return $"读浏览器会话失败：{ex.Message}";
        }

        if (string.IsNullOrWhiteSpace(cookie))
        {
            // 主浏览器里没有 115 会话：提示到该浏览器登录一次（登录态由主 profile 持久化）
            await D115Service.EnsureWangpanPageAsync(port, ct);
            return "主浏览器没有 115 登录 Cookie：请先在 115Chrome 里登录 115（登录态由该浏览器持久化）";
        }

        // 3. 保活校验
        var (ok, kind) = await ValidateSessionAsync(cookie, ua, ct);
        if (!ok)
        {
            if (kind == "auth")
            {
                _authFailReported = true;
                return "115 登录态已失效：本轮未写入；不做自动重登，请手动重新登录后重试";
            }
            return "保活校验未通过（网络/服务瞬时异常），本轮未写入";
        }
        _authFailReported = false;

        // 4. 写共享 Redis（TTL > 间隔，默认 2h；写时一并更新 d115:updated）
        var ttl = D115RedisSessionStore.DefaultTtlSeconds;
        var written = await D115RedisSessionStore.WriteAsync(cookie, ua, ttl);
        if (written)
        {
            Log.Debug($"[D115Refresh] 已刷新并写入 Redis d115:cookie (+{ttl}s)");
            return $"已抓取并写入 Redis（+{ttl}s）";
        }
        Log.Debug("[D115Refresh] 写入 Redis 失败：未配置 Redis:ConnectionString 或 Redis 不可达，本轮会话未共享（Win 面板 / headless 读不到）");
        return "已抓取但写入 Redis 失败：未配置 Redis:ConnectionString 或 Redis 不可达";
    }

    /// <summary>对 webapi.115.com/files 做一次真实请求：区分「登录失效」与「瞬时网络/服务异常」。</summary>
    private static async Task<(bool ok, string kind)> ValidateSessionAsync(string cookie, string ua, CancellationToken ct)
    {
        try
        {
            var url = "https://webapi.115.com/files?aid=1&cid=0&o=user_ptime&asc=0&offset=0&show_dir=1&limit=1&format=json&fc_mix=0";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("User-Agent", ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://115.com/");
            using var resp = await _http.SendAsync(req, ct);

            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                return (false, "auth");
            if ((int)resp.StatusCode >= 500)
                return (false, "network");

            var json = await resp.Content.ReadAsStringAsync(ct);
            var root = JObject.Parse(json);
            var state = root["state"];   // true/false 或 0/1
            var errno = root["errno"];   // 错误码，0 正常
            var okState = state == null || (state.Type == JTokenType.Boolean ? state.ToObject<bool>() : state.Value<long>() != 0);
            var okErrno = errno == null || errno.Value<long>() == 0;
            return okState && okErrno ? (true, "") : (false, "auth");
        }
        catch (Exception ex)
        {
            Log.Debug($"[D115Refresh] 保活请求异常（按瞬时跳过）: {ex.Message}");
            return (false, "network");
        }
    }

    /// <summary>保证主 profile 的 115Chrome 带调试端口在跑；就绪即复用，绝不重复拉起 / 绝不杀进程。</summary>
    private static async Task<(bool ok, string reason)> EnsureBrowserAsync(int port, CancellationToken ct)
    {
        if (await D115Service.IsCdpAvailableAsync(port, TimeSpan.FromSeconds(2))) return (true, "");

        var chromePath = ResolveChromePath();
        if (chromePath == null)
        {
            _disabled = true;
            return (false, "115Chrome 未安装/未配置（D115:ChromePath），已禁用 115 会话保鲜");
        }

        // 主 profile 已有一个 115Chrome 在跑但没带调试端口时，Chromium 单实例会把新拉起转发给旧进程
        // 并退出（端口永远不开）。绝不 kill 用户浏览器：提示后本轮跳过，等用户关闭后由程序自动带参拉起。
        if (Running115ChromeExists())
        {
            return (false, "主 115Chrome 正在运行但未带 --remote-debugging-port：请关闭它后点「重新抓取」，程序会自动以调试端口拉起");
        }

        var udd = ResolveUserDataDir();
        try
        {
            Directory.CreateDirectory(udd);
        }
        catch { /* 目录创建失败不致命，交由后续轮询暴露 */ }

        try
        {
            var psi = new ProcessStartInfo(chromePath) { UseShellExecute = false };
            psi.ArgumentList.Add($"--user-data-dir={udd}");
            psi.ArgumentList.Add($"--remote-debugging-port={port}");
            psi.ArgumentList.Add("--no-first-run");
            psi.ArgumentList.Add("--no-default-browser-check");
            psi.ArgumentList.Add("--disable-session-crashed-bubble");
            psi.ArgumentList.Add("https://115.com/");
            Process.Start(psi); // 分离进程；不持有引用、不 Dispose，避免连带关闭浏览器
        }
        catch (Exception ex)
        {
            Log.Debug($"[D115Refresh] 启动 115Chrome 失败: {ex.Message}");
            return (false, $"启动 115Chrome 失败：{ex.Message}");
        }

        // 轮询调试端口就绪（1s × 60）
        for (var i = 0; i < 60 && !ct.IsCancellationRequested; i++)
        {
            if (await D115Service.IsCdpAvailableAsync(port, TimeSpan.FromSeconds(1))) return (true, "");
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            catch (OperationCanceledException)
            {
                return (false, "操作已取消");
            }
        }
        return (false, "115Chrome 启动后 60s 未就绪，请关闭它后重试「重新抓取」");
    }

    /// <summary>是否已有 115Chrome 进程在跑（用于在主 profile 单实例冲突时提示而非重复拉起）。</summary>
    private static bool Running115ChromeExists()
    {
        try
        {
            return Process.GetProcessesByName("115chrome").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveChromePath()
    {
        if (!string.IsNullOrWhiteSpace(D115Setting.ChromePath) && File.Exists(D115Setting.ChromePath))
            return D115Setting.ChromePath;
        if (File.Exists(D115Setting.DefaultChromePath))
            return D115Setting.DefaultChromePath;
        return null;
    }

    private static string ResolveUserDataDir()
        => !string.IsNullOrWhiteSpace(D115Setting.UserDataDir)
            ? D115Setting.UserDataDir
            : D115Setting.DefaultUserDataDir;
}