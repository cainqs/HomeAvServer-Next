using StackExchange.Redis;
using System.Text.Json;

namespace JavLibraryCrawler.Services;

public class RedisCacheService
{
    // 扩展没有提供实际 Cookie 过期时间时的兜底 TTL。Chrome 扩展上传的 cf_clearance
    // 会按浏览器给出的 expirationDate 精确设置；真正的失效仍由直连命中 challenge 时 ClearCache 清理。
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
    private static string GetSessionMetaKey(string host) => $"{host}:session:meta";
    private static string GetSessionInvalidatedKey(string host) => $"{host}:session:refresh-requested";

    public sealed class JavLibrarySessionInfo
    {
        public bool HasCookie { get; set; }
        public bool HasUserAgent { get; set; }
        public int CookieLength { get; set; }
        public int UserAgentLength { get; set; }
        public string UpdatedAt { get; set; } = "";
        public string ExpiresAt { get; set; } = "";
        public string Source { get; set; } = "";
        public long? TtlSeconds { get; set; }
        public bool NeedsRefresh { get; set; }
        public bool RefreshRequested { get; set; }
    }

    private sealed class JavLibrarySessionMeta
    {
        public DateTimeOffset UpdatedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public string Source { get; set; } = "";
    }

    /// <summary>
    /// 保存 Chrome 扩展上传的 JavLibrary 会话。Cookie/UA 使用同一个实际到期时间；
    /// 不在日志中记录 Cookie 值。
    /// </summary>
    public void SaveJavLibrarySession(string cookie, string userAgent, DateTimeOffset? expiresAt, string? source)
    {
        if (_db == null) throw new InvalidOperationException("Redis 未连接");
        if (string.IsNullOrWhiteSpace(cookie)) throw new ArgumentException("Cookie 不能为空", nameof(cookie));
        if (string.IsNullOrWhiteSpace(userAgent)) throw new ArgumentException("User-Agent 不能为空", nameof(userAgent));

        var now = DateTimeOffset.UtcNow;
        var ttl = TimeSpan.FromMinutes(CookieExpiryMinutes);
        if (expiresAt.HasValue)
        {
            ttl = expiresAt.Value.ToUniversalTime() - now;
            if (ttl <= TimeSpan.Zero) throw new InvalidOperationException("cf_clearance 已过期");
        }

        var meta = new JavLibrarySessionMeta
        {
            UpdatedAt = now,
            ExpiresAt = expiresAt?.ToUniversalTime(),
            Source = string.IsNullOrWhiteSpace(source) ? "chrome-extension" : source.Trim()
        };

        _db.StringSet(GetCookieKey("javlibrary"), cookie, ttl);
        _db.StringSet(GetUserAgentKey("javlibrary"), userAgent, ttl);
        _db.StringSet(GetSessionMetaKey("javlibrary"), JsonSerializer.Serialize(meta), ttl);
        _db.KeyDelete(GetSessionInvalidatedKey("javlibrary"));
        _logger.LogInformation(
            "Saved JavLibrary session from {Source}: cookieLength={CookieLength}, userAgentLength={UserAgentLength}, ttlMinutes={TtlMinutes}",
            meta.Source, cookie.Length, userAgent.Length, Math.Max(0, ttl.TotalMinutes));
    }

    public JavLibrarySessionInfo GetJavLibrarySessionInfo()
    {
        if (_db == null)
            return new JavLibrarySessionInfo { NeedsRefresh = true };

        var cookie = _db.StringGet(GetCookieKey("javlibrary"));
        var ua = _db.StringGet(GetUserAgentKey("javlibrary"));
        var ttl = _db.KeyTimeToLive(GetCookieKey("javlibrary"));
        JavLibrarySessionMeta? meta = null;
        try
        {
            var raw = _db.StringGet(GetSessionMetaKey("javlibrary"));
            if (raw.HasValue) meta = JsonSerializer.Deserialize<JavLibrarySessionMeta>(raw.ToString());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse JavLibrary session metadata");
        }

        var hasCookie = cookie.HasValue && !string.IsNullOrWhiteSpace(cookie.ToString());
        var hasUa = ua.HasValue && !string.IsNullOrWhiteSpace(ua.ToString());
        var expiresAt = meta?.ExpiresAt;
        var expired = expiresAt.HasValue && expiresAt.Value <= DateTimeOffset.UtcNow;
        var refreshRequested = _db.KeyExists(GetSessionInvalidatedKey("javlibrary"));
        return new JavLibrarySessionInfo
        {
            HasCookie = hasCookie,
            HasUserAgent = hasUa,
            CookieLength = hasCookie ? cookie.ToString().Length : 0,
            UserAgentLength = hasUa ? ua.ToString().Length : 0,
            UpdatedAt = meta?.UpdatedAt.ToString("O") ?? "",
            ExpiresAt = expiresAt?.ToString("O") ?? "",
            Source = meta?.Source ?? "",
            TtlSeconds = ttl.HasValue ? (long)Math.Max(0, ttl.Value.TotalSeconds) : null,
            NeedsRefresh = !hasCookie || !hasUa || expired || refreshRequested,
            RefreshRequested = refreshRequested
        };
    }

    public void SaveCookie(string host, string cookie)
    {
        if (_db == null) return;
        var key = GetCookieKey(host);
        _db.StringSet(key, cookie, TimeSpan.FromMinutes(CookieExpiryMinutes));
        _db.KeyDelete(GetSessionInvalidatedKey(host));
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

    public void ClearCache(string host, bool requestRefresh = false, string? reason = null)
    {
        if (_db == null) return;
        _db.KeyDelete(GetCookieKey(host));
        _db.KeyDelete(GetUserAgentKey(host));
        _db.KeyDelete(GetSessionMetaKey(host));
        if (requestRefresh)
        {
            // 保留一个短 TTL 的失效信号：扩展看到后不会把浏览器里尚未过期但已被
            // Cloudflare 拒绝的旧 Cookie 原样传回，而会先让正常 Chrome 重新导航/刷新。
            var value = $"{DateTimeOffset.UtcNow:O}|{reason ?? "challenge"}";
            _db.StringSet(GetSessionInvalidatedKey(host), value, TimeSpan.FromHours(1));
        }
        else
        {
            _db.KeyDelete(GetSessionInvalidatedKey(host));
        }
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
