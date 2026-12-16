using Managers;
using Managers.Settings;
using System.Threading.Tasks;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 115 登录会话的共享存储（Redis，跨机器互通）：
/// 登录态由引擎机（Mac）的自动化 115Chrome 按需经 CDP 直读（D115Service.GetSessionAsync）；
/// 共享 Redis 作为跨端兜底——本机 D115Service 兜底读取，UI（WinForms「115下载」Tab / 网页面板）
/// 可手动填写保存或清空。Windows 端已于 2026-12-03 停用 D115SessionRefreshService 周期写入。
/// 三个 key 不带机器作用域（与爬虫 {host}:cookie 相同约定），Windows 与 Mac 指向同一
/// Redis host 时天然互通。走 Managers.RedisClient（CSRedis），异常已被吞掉、永不抛出。
/// </summary>
public static class D115RedisSessionStore
{
    /// <summary>完整 Cookie 串（"name=value; ..."，格式同 ReadCookieAndUaAsync 产物）。</summary>
    public const string CookieKey = "d115:cookie";

    /// <summary>浏览器 User-Agent 串。</summary>
    public const string UserAgentKey = "d115:useragent";

    /// <summary>最后成功写入时间（Unix 秒，字符串存）。过期/未获取时与 cookie 一起消失。</summary>
    public const string UpdatedKey = "d115:updated";

    /// <summary>会话 TTL（秒）：默认 2h；手动保存与周期刷新共用，保证严格大于最长刷新间隔。</summary>
    public static int DefaultTtlSeconds => Math.Max(7200, D115Setting.RefreshIntervalMinutes * 120);

    public static async Task<(string? cookie, string? ua)> ReadAsync()
    {
        var rc = await new RedisClient().GetASync<string>(CookieKey);
        var ru = await new RedisClient().GetASync<string>(UserAgentKey);
        return (string.IsNullOrWhiteSpace(rc) ? null : rc,
                string.IsNullOrWhiteSpace(ru) ? null : ru);
    }

    /// <summary>读会话 + 最后更新时间（Unix 秒，无则 null）。供 UI 展示「过期 / 未获取」。</summary>
    public static async Task<(string? cookie, string? ua, long? updatedAt)> ReadWithMetaAsync()
    {
        var (c, u) = await ReadAsync();
        var upd = await new RedisClient().GetASync<string>(UpdatedKey);
        var parsed = long.TryParse(upd, out var v) ? v : 0;
        return (c, u, parsed > 0 ? parsed : null);
    }

    /// <summary>保存会话（手动填写）：cookie/ua 两者皆空 = 清空缓存；否则以默认 TTL 写 cookie+ua+时间。</summary>
    public static async Task<bool> SaveManualAsync(string? cookie, string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(cookie) && string.IsNullOrWhiteSpace(userAgent))
            return await ClearAsync();
        return await WriteAsync(cookie ?? "", userAgent ?? "", DefaultTtlSeconds);
    }

    /// <summary>写会话，TTL 秒有效，并写最后更新时间。Redis 未配置/不可达时静默返回 false，不抛异常。</summary>
    public static async Task<bool> WriteAsync(string cookie, string ua, int ttlSeconds)
    {
        var ok1 = await new RedisClient().SetASync(CookieKey, cookie, ttlSeconds);
        var ok2 = await new RedisClient().SetASync(UserAgentKey, ua, ttlSeconds);
        var ok3 = await new RedisClient().SetASync(UpdatedKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ttlSeconds);
        return ok1 && ok2 && ok3;
    }

    /// <summary>清空缓存的 115 登录会话。</summary>
    public static async Task<bool> ClearAsync()
    {
        await new RedisClient().DelASync(CookieKey);
        await new RedisClient().DelASync(UserAgentKey);
        await new RedisClient().DelASync(UpdatedKey);
        return true;
    }
}