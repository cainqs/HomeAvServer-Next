using StackExchange.Redis;
using System.Text.Json;

namespace JavLibraryCrawler.Services;

public class RedisCacheService
{
    // JavLibrary 的 Cloudflare cf_clearance 有效期较长；两次定时抓取间隔 12h，
    // 15 分钟会在任务结束后很快丢失，导致下一次直连退化为 FlareSolverr。保留 7 天，
    // 真正的失效仍由直连命中 challenge 时 ClearCache 清理。
    private const int CookieExpiryMinutes = 7 * 24 * 60;
    private const string VideosCacheKey = "videos:all";
    private static readonly TimeSpan VideosCacheExpiry = TimeSpan.FromHours(24);

    private ConnectionMultiplexer? _redis;
    private IDatabase? _db;
    private readonly ILogger<RedisCacheService> _logger;

    // INFO 命令需要 admin 模式，健康检查用单独的一条 admin 连接（懒加载）。
    private ConnectionMultiplexer? _admin;

    public RedisCacheService(ILogger<RedisCacheService> logger)
    {
        _logger = logger;
        var host = CrawlerSetting.RedisConnection;
        if (string.IsNullOrEmpty(host))
        {
            _logger.LogWarning("Redis 未配置（Crawler:RedisConnection 为空），缓存功能禁用");
            return;
        }

        try
        {
            _redis = ConnectionMultiplexer.Connect(host);
            _db = _redis.GetDatabase();
            _logger.LogInformation("Connected to Redis at {RedisHost}", host);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Redis 连接失败（{RedisHost}），缓存功能禁用", host);
        }
    }

    /// <summary>配置页修改 Redis 后热生效：断开旧连接并按新 CrawlerSetting.RedisConnection 重连。</summary>
    public void Reconfigure()
    {
        try { _redis?.Dispose(); } catch { }
        try { _admin?.Dispose(); } catch { }
        _redis = null; _db = null; _admin = null;

        var host = CrawlerSetting.RedisConnection;
        if (string.IsNullOrEmpty(host)) return;
        try
        {
            _redis = ConnectionMultiplexer.Connect(host);
            _db = _redis.GetDatabase();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Redis 重连失败（{RedisHost}），缓存功能禁用", host);
        }
    }

    private ConnectionMultiplexer? Admin
    {
        get
        {
            var host = CrawlerSetting.RedisConnection;
            if (string.IsNullOrEmpty(host)) return null;
            return _admin ??= ConnectionMultiplexer.Connect($"{host},allowAdmin=true,abortConnect=false");
        }
    }

    private static string GetCookieKey(string host) => $"{host}:cookie";
    private static string GetUserAgentKey(string host) => $"{host}:useragent";

    public void SaveCookie(string host, string cookie)
    {
        if (_db == null) return;
        var key = GetCookieKey(host);
        _db.StringSet(key, cookie, TimeSpan.FromMinutes(CookieExpiryMinutes));
        _logger.LogInformation("Saved cookie to Redis for {Host}, expires in {Minutes} minutes", host, CookieExpiryMinutes);
    }

    public string? GetCookie(string host)
    {
        if (_db == null) return null;
        var key = GetCookieKey(host);
        var value = _db.StringGet(key);
        if (value.HasValue)
        {
            _logger.LogInformation("Retrieved cookie from Redis for {Host}", host);
            return value.ToString();
        }
        return null;
    }

    public void SaveUserAgent(string host, string userAgent)
    {
        if (_db == null) return;
        var key = GetUserAgentKey(host);
        _db.StringSet(key, userAgent, TimeSpan.FromMinutes(CookieExpiryMinutes));
        _logger.LogInformation("Saved user-agent to Redis for {Host}", host);
    }

    public string? GetUserAgent(string host)
    {
        if (_db == null) return null;
        var key = GetUserAgentKey(host);
        var value = _db.StringGet(key);
        if (value.HasValue)
        {
            _logger.LogInformation("Retrieved user-agent from Redis for {Host}", host);
            return value.ToString();
        }
        return null;
    }

    public void ClearCache(string host)
    {
        if (_db == null) return;
        _db.KeyDelete(GetCookieKey(host));
        _db.KeyDelete(GetUserAgentKey(host));
        _logger.LogInformation("Cleared cache from Redis for {Host}", host);
    }

    public bool HasCache(string host)
    {
        if (_db == null) return false;
        return _db.KeyExists(GetCookieKey(host)) || _db.KeyExists(GetUserAgentKey(host));
    }

    // Legacy methods for backwards compatibility with javlibrary
    public void SaveCookie(string cookie) => SaveCookie("javlibrary", cookie);
    public string? GetCookie() => GetCookie("javlibrary");
    public void SaveUserAgent(string userAgent) => SaveUserAgent("javlibrary", userAgent);
    public string? GetUserAgent() => GetUserAgent("javlibrary");
    public void ClearCache() => ClearCache("javlibrary");
    public bool HasCache() => HasCache("javlibrary");

    // Video cache methods
    public async Task SetVideosCacheAsync(string json)
    {
        if (_db == null) return;
        try
        {
            await _db.StringSetAsync(VideosCacheKey, json, VideosCacheExpiry);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to set videos cache");
        }
    }

    public string? GetVideosCache()
    {
        if (_db == null) return null;
        return _db.StringGet(VideosCacheKey);
    }

    public void ClearVideosCache()
    {
        _db?.KeyDelete(VideosCacheKey);
    }

    /// <summary>
    /// Dashboard 健康检查：连接状态、内存使用量、键数量、版本。
    /// </summary>
    public async Task<object> GetHealthAsync()
    {
        // 启动瞬间连接失败时（Redis 短暂不可达）在此懒重连自愈。
        if (_redis == null || _db == null) Reconfigure();

        if (_redis == null || _db == null)
        {
            return new
            {
                connected = false,
                host = CrawlerSetting.RedisConnection,
                usedMemory = 0L,
                usedMemoryHuman = "",
                totalMemory = 0L,
                keyCount = 0L,
                version = "",
                error = "未配置"
            };
        }

        var connected = _redis.IsConnected;
        long keyCount = 0;
        long usedMemory = 0;
        long totalMemory = 0;
        string? usedMemoryHuman = "";
        string? version = "";
        string? infoError = null;

        if (connected)
        {
            // 键数量（普通命令）
            try
            {
                var dbsize = await _db.ExecuteAsync("DBSIZE");
                long.TryParse(dbsize.ToString(), out keyCount);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Redis DBSIZE failed");
            }

            // 内存 / 版本（INFO 需要 admin 连接）
            try
            {
                var endpoint = _redis.GetEndPoints().FirstOrDefault();
                if (endpoint != null && Admin?.IsConnected == true)
                {
                    var server = Admin.GetServer(endpoint);
                    var memoryInfo = ParseInfo(server.Info("memory"));
                    var serverInfo = ParseInfo(server.Info("server"));

                    memoryInfo.TryGetValue("used_memory", out var usedStr);
                    memoryInfo.TryGetValue("used_memory_human", out usedMemoryHuman);
                    serverInfo.TryGetValue("total_system_memory", out var totalStr);
                    serverInfo.TryGetValue("redis_version", out version);

                    long.TryParse(usedStr, out usedMemory);
                    long.TryParse(totalStr, out totalMemory);
                }
            }
            catch (Exception ex)
            {
                infoError = ex.Message;
                _logger.LogWarning(ex, "Redis INFO failed");
            }
        }

        return new
        {
            connected,
            host = CrawlerSetting.RedisConnection,
            usedMemory,
            usedMemoryHuman,
            totalMemory,
            keyCount,
            version,
            error = infoError
        };
    }

    private static Dictionary<string, string> ParseInfo(IEnumerable<IGrouping<string, KeyValuePair<string, string>>>? info)
    {
        var result = new Dictionary<string, string>();
        if (info == null) return result;

        foreach (var group in info)
        {
            foreach (var kv in group)
            {
                result[kv.Key] = kv.Value;
            }
        }

        return result;
    }
}
