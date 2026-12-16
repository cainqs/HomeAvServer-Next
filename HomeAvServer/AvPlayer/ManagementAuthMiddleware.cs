using Managers.Settings;
using Microsoft.AspNetCore.Http;
using System.Security.Cryptography;
using System.Text;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// Management(3200) / 门户反代 的 /api/* 条件鉴权中间件。
/// <list type="bullet">
/// <item>仅当部署环境在 appsettings 配置了非空 <c>AvPlayer:AuthToken</c> 时启用；未配置则完全放行——保持历史 LAN 免验证行为。</item>
/// <item>保护所有 <c>/api/</c> 路径（ManagementApi + JavLibrary 端点 + 门户反代请求）；静态 UI / 播放器 / 缩略图不拦截。</item>
/// <item>令牌携带方式三种任选：<c>X-Auth-Token</c> 头 / <c>Authorization: Bearer</c> / <c>?token=</c> 查询参数（m3u 流地址带 token 用）。</item>
/// <item><c>/api/auth/status</c> 公开：SPA 探测「本部署是否需要令牌」（只回布尔，绝不回令牌本体）。</item>
/// </list>
/// </summary>
public static class ManagementAuthMiddleware
{
    public static Func<HttpContext, RequestDelegate, Task> Create() => async (HttpContext context, RequestDelegate next) =>
    {
        var path = context.Request.Path.Value ?? "/";
        var isApiPath = path.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
                        && (path.Length == 4 || path[4] == '/');

        if (isApiPath && !path.Equals("/api/auth/status", StringComparison.OrdinalIgnoreCase))
        {
            var expected = AvPlayerSetting.AuthToken;
            if (!string.IsNullOrEmpty(expected))
            {
                var provided = TokenFrom(context.Request);
                if (!SafeEquals(provided, expected))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.ContentType = "application/json; charset=utf-8";
                    await context.Response.WriteAsJsonAsync(new { error = "未授权：缺少或错误的访问令牌" });
                    return;
                }
            }
        }

        await next(context);
    };

    private static string? TokenFrom(HttpRequest request)
    {
        var query = request.Query["token"].ToString();
        if (!string.IsNullOrEmpty(query)) return query;

        var header = request.Headers["X-Auth-Token"].ToString();
        if (!string.IsNullOrEmpty(header)) return header;

        var auth = request.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return auth.Substring("Bearer ".Length).Trim();
        }

        return null;
    }

    /// <summary>恒定时间比较，避免按长度/字符逐步比对被时序侧信道枚举；长度不同直接返回 false。</summary>
    private static bool SafeEquals(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a.Length != b.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(a),
            Encoding.UTF8.GetBytes(b));
    }
}