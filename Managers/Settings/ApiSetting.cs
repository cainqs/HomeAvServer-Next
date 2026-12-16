namespace Managers.Settings;

/// <summary>
/// WinForms 的 API 模式配置：
/// <list type="bullet">
/// <item><c>local</c>  —— 自托管 kernel（启动 AvPlayer 3100 + Management 3200 + 爬虫后台任务）。</item>
/// <item><c>remote</c> —— 不启动 kernel，后端操作（去重/重命名/搜索等）通过 <see cref="RemoteUrl"/>
/// 走远端 Management API（见 <c>Backend</c> 门面）；本地文件扫描/播放/移动/Redis 缓存仍走本地。</item>
/// </list>
/// </summary>
public class ApiSetting
{
    public static string Mode = "local";
    public static string RemoteUrl = "";

    // 判定是否走本地。remote 模式只有在「配了有效远端地址」时才真的走 remote 分支；
    // 若 Mode 误为 remote 但 RemoteUrl 为空/非 http(s)，降级走本地，避免把本机盘符路径
    // 发给一个不存在的服务器而静默「找到 0 文件」（见 Backend.RunLocalOrRemote 双路调度）。
    public static bool IsLocal =>
        !string.Equals(Mode, "remote", StringComparison.OrdinalIgnoreCase)
        || !IsValidRemoteUrl(RemoteUrl);

    private static bool IsValidRemoteUrl(string url)
    {
        var trimmed = (url ?? "").Trim();
        try
        {
            var uri = new Uri(trimmed);
            return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        }
        catch
        {
            return false;
        }
    }
}
