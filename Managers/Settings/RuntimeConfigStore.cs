using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using JavLibraryCrawler;

namespace Managers.Settings;

/// <summary>部署目录 runtime-config.json 的结构（统一配置中心，明文，局域网自用）。</summary>
public sealed class RuntimeConfigSnapshot
{
    public DbSection Database { get; set; } = new();
    public RedisSection Redis { get; set; } = new();
    public BarkSection Bark { get; set; } = new();
    public JellyfinSection Jellyfin { get; set; } = new();
    public ScheduleSection Schedule { get; set; } = new();
    // 以下新段不预初始化：缺失（旧 runtime-config.json）时为 null，Apply 跳过，避免用默认值覆盖现有配置。
    public CrawlerSection Crawler { get; set; }
    public EverythingSection Everything { get; set; }
    public ProxySection Proxy { get; set; }
    public AuthSection Auth { get; set; }
    public PortsSection Ports { get; set; }
    public IgnoreSection Ignore { get; set; }
    public WolSection Wol { get; set; }

    public sealed class CrawlerSection
    {
        public string FetchMode { get; set; } = "FlareSolverr";
        public string FlareSolverrUrl { get; set; } = "";
        public string ScraplingUrl { get; set; } = "";
        public int ScraplingWorkers { get; set; } = 4;
        public int MagnetSearchConcurrency { get; set; } = 2;
        public int MagnetSearchDelayMs { get; set; } = 2000;
    }

    public sealed class EverythingSection
    {
        public string BaseUrl { get; set; } = "";
        public List<string> TargetDrives { get; set; } = new();
        public List<string> TargetFolders { get; set; } = new();
    }

    public sealed class ProxySection
    {
        public string Url { get; set; } = "";
        public string Token { get; set; } = "";
        public string GroupName { get; set; } = "";
    }

    public sealed class AuthSection
    {
        public string Token { get; set; } = "";
    }

    public sealed class PortsSection
    {
        public int AvPlayer { get; set; } = 3100;
        public int Management { get; set; } = 3200;
        public int Portal { get; set; } = 3000;
        public int Jellyfin { get; set; } = 3400;
        public int D115 { get; set; } = 9300;
    }

    public sealed class IgnoreSection
    {
        public List<string> Prefixes { get; set; } = new();
    }

    public sealed class WolSection
    {
        public string Broadcast { get; set; } = "";
        public int Port { get; set; } = 30000;
    }

    public sealed class DbSection
    {
        public string Host { get; set; } = "";
        public int Port { get; set; } = 9097;
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
        public string Database { get; set; } = "javlibrary";
    }

    public sealed class RedisSection
    {
        public string Host { get; set; } = "";
        public string Password { get; set; } = "";
    }

    public sealed class BarkSection
    {
        public string Url { get; set; } = "";
        /// <summary>旧单一 key（兼容旧客户端/旧 runtime-config.json）；等价于 Keys[DefaultKey]。</summary>
        public string Key { get; set; } = "";
        /// <summary>默认发送目标名称（Keys 中的名称），默认 "device1"。</summary>
        public string DefaultKey { get; set; } = "device1";
        /// <summary>多个设备 key：名称 → device_key（如 device1=设备A、device2=设备B）。null 表示旧客户端未提供。</summary>
        public Dictionary<string, string> Keys { get; set; }
    }

    public sealed class JellyfinSection
    {
        public bool Enabled { get; set; }
        public string Host { get; set; } = "0.0.0.0";
        public int Port { get; set; } = 3400;
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
        public string LibraryName { get; set; } = "AV";
        public List<string> Directories { get; set; } = new();
    }

    public sealed class ScheduleSection
    {
        public bool CrawlEnabled { get; set; } = true;
        public List<int> CrawlHours { get; set; } = new() { 6, 18 };
    }
}

/// <summary>
/// 统一运行时配置：部署目录的 runtime-config.json 叠加在 appsettings 之上，
/// 配置页写入此文件（不随部署覆盖），并把值应用到各静态设置类。
/// </summary>
public static class RuntimeConfigStore
{
    public static string FilePath { get; private set; } = "";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static void Load(string basePath)
    {
        FilePath = Path.Combine(basePath, "runtime-config.json");
        try
        {
            if (!File.Exists(FilePath)) return;
            var snap = JsonSerializer.Deserialize<RuntimeConfigSnapshot>(File.ReadAllText(FilePath), JsonOpts);
            if (snap != null) Apply(snap);
        }
        catch { /* 配置损坏时保持 appsettings 生效 */ }
    }

    public static RuntimeConfigSnapshot Current()
    {
        var (redisHost, redisPwd) = ParseRedis(CrawlerSetting.RedisConnection);
        return new RuntimeConfigSnapshot
        {
            Database = new()
            {
                Host = CrawlerSetting.DbHost ?? "",
                Port = CrawlerSetting.DbPort,
                Username = CrawlerSetting.DbUsername ?? "",
                Password = CrawlerSetting.DbPassword ?? "",
                Database = CrawlerSetting.DbDatabase ?? "javlibrary"
            },
            Redis = new() { Host = redisHost, Password = redisPwd },
            Bark = new()
            {
                Url = CrawlerSetting.BarkUrl ?? "",
                Key = CrawlerSetting.BarkKey ?? "",
                DefaultKey = string.IsNullOrWhiteSpace(CrawlerSetting.BarkDefaultKey) ? "device1" : CrawlerSetting.BarkDefaultKey,
                Keys = new Dictionary<string, string>(CrawlerSetting.BarkKeys ?? new(StringComparer.OrdinalIgnoreCase))
            },
            Jellyfin = new()
            {
                Enabled = JellyfinSetting.Enabled,
                Host = JellyfinSetting.Host ?? "0.0.0.0",
                Port = JellyfinSetting.Port,
                Username = JellyfinSetting.Username ?? "",
                Password = JellyfinSetting.Password ?? "",
                LibraryName = JellyfinSetting.LibraryName ?? "AV",
                Directories = new List<string>(JellyfinSetting.Directories ?? new())
            },
            Schedule = new()
            {
                CrawlEnabled = CrawlerSetting.CrawlEnabled,
                CrawlHours = (CrawlerSetting.CrawlHours ?? new int[0]).ToList()
            },
            Crawler = new()
            {
                FetchMode = CrawlerSetting.FetchMode.ToString(),
                FlareSolverrUrl = CrawlerSetting.FlareSolverrUrl ?? "",
                ScraplingUrl = CrawlerSetting.ScraplingUrl ?? "",
                ScraplingWorkers = CrawlerSetting.ScraplingWorkers,
                MagnetSearchConcurrency = CrawlerSetting.MagnetSearchConcurrency,
                MagnetSearchDelayMs = CrawlerSetting.MagnetSearchDelayMs
            },
            Everything = new()
            {
                BaseUrl = CrawlerSetting.EverythingBaseUrl ?? "",
                TargetDrives = new List<string>(CrawlerSetting.EverythingTargetDrives ?? new()),
                TargetFolders = new List<string>(CrawlerSetting.EverythingTargetFolders ?? new())
            },
            Proxy = new()
            {
                Url = !string.IsNullOrEmpty(CrawlerSetting.ProxyBaseUrl) ? CrawlerSetting.ProxyBaseUrl : (AppSetting.OpenClashUrl ?? ""),
                Token = !string.IsNullOrEmpty(CrawlerSetting.ProxyToken) ? CrawlerSetting.ProxyToken : (AppSetting.OpenClashToken ?? ""),
                GroupName = !string.IsNullOrEmpty(CrawlerSetting.ProxyGroupName) ? CrawlerSetting.ProxyGroupName : (AppSetting.OpenClashGroupName ?? "")
            },
            Auth = new() { Token = AvPlayerSetting.AuthToken ?? "" },
            Ports = new()
            {
                AvPlayer = AvPlayerSetting.Port,
                Management = ManagementSetting.Port,
                Portal = PortalSetting.Port,
                Jellyfin = JellyfinSetting.Port,
                D115 = D115Setting.Port
            },
            Ignore = new() { Prefixes = new List<string>(SearchSetting.IgnoreFileName ?? new()) },
            Wol = new() { Broadcast = CrawlerSetting.WolBroadcast ?? "", Port = ManagementSetting.WakeOnLanPort }
        };
    }

    public static void ApplyAndSave(RuntimeConfigSnapshot c)
    {
        Apply(c);
        try
        {
            if (!string.IsNullOrEmpty(FilePath))
                File.WriteAllText(FilePath, JsonSerializer.Serialize(c, JsonOpts));
        }
        catch { /* 写盘失败不影响已应用的内存配置 */ }
    }

    public static void Apply(RuntimeConfigSnapshot c)
    {
        var db = c.Database ?? new();
        CrawlerSetting.DbHost = db.Host ?? "";
        CrawlerSetting.DbPort = db.Port > 0 ? db.Port : 9097;
        CrawlerSetting.DbUsername = db.Username ?? "";
        CrawlerSetting.DbPassword = db.Password ?? "";
        CrawlerSetting.DbDatabase = string.IsNullOrWhiteSpace(db.Database) ? "javlibrary" : db.Database;

        var redis = BuildRedis(c.Redis?.Host, c.Redis?.Password);
        CrawlerSetting.RedisConnection = redis;
        RedisSetting.ConnectionString = redis;

        CrawlerSetting.BarkUrl = c.Bark?.Url ?? "";
        // 多 key 合并：新客户端带 Keys 时整体替换；旧客户端（仅 Key）只更新默认目标的 key，保留其余 key。
        var barkDefault = (c.Bark?.DefaultKey ?? "").Trim();
        if (barkDefault.Length == 0) barkDefault = "device1";
        var barkKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (c.Bark?.Keys != null)
        {
            foreach (var kv in c.Bark.Keys)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    barkKeys[kv.Key.Trim()] = kv.Value.Trim();
            }
            if (!string.IsNullOrWhiteSpace(c.Bark.Key) && !barkKeys.ContainsKey(barkDefault))
                barkKeys[barkDefault] = c.Bark.Key.Trim();
        }
        else
        {
            foreach (var kv in CrawlerSetting.BarkKeys ?? new Dictionary<string, string>())
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    barkKeys[kv.Key] = kv.Value;
            }
            if (!string.IsNullOrWhiteSpace(c.Bark?.Key))
                barkKeys[barkDefault] = c.Bark.Key.Trim();
        }
        if (!barkKeys.ContainsKey(barkDefault))
        {
            // 默认目标不在已配置的 key 里：回退到 device1（若存在），否则取第一个
            if (barkKeys.ContainsKey("device1")) barkDefault = "device1";
            else if (barkKeys.Count > 0) barkDefault = barkKeys.Keys.First();
        }
        CrawlerSetting.BarkKeys = barkKeys;
        CrawlerSetting.BarkDefaultKey = barkDefault;

        var j = c.Jellyfin ?? new();
        JellyfinSetting.Enabled = j.Enabled;
        JellyfinSetting.Host = string.IsNullOrWhiteSpace(j.Host) ? "0.0.0.0" : j.Host;
        JellyfinSetting.Port = j.Port > 0 ? j.Port : 3400;
        JellyfinSetting.Username = j.Username ?? "";
        JellyfinSetting.Password = j.Password ?? "";
        JellyfinSetting.LibraryName = string.IsNullOrWhiteSpace(j.LibraryName) ? "AV" : j.LibraryName;
        JellyfinSetting.Directories = new List<string>((j.Directories ?? new()).Where(d => !string.IsNullOrWhiteSpace(d)));

        var s = c.Schedule ?? new();
        CrawlerSetting.CrawlEnabled = s.CrawlEnabled;
        var hours = (s.CrawlHours ?? new()).Where(h => h >= 0 && h < 24).Distinct().OrderBy(h => h).ToArray();
        CrawlerSetting.CrawlHours = hours.Length > 0 ? hours : new[] { 6, 18 };

        // 抓取后端（缺失段则不动）
        if (c.Crawler != null)
        {
            var cr = c.Crawler;
            if (!string.IsNullOrWhiteSpace(cr.FetchMode) &&
                Enum.TryParse<CrawlerFetchMode>(cr.FetchMode, ignoreCase: true, out var fm))
            {
                CrawlerSetting.FetchMode = fm;
                try { FetcherConfigStore.Save(fm); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(cr.FlareSolverrUrl)) CrawlerSetting.FlareSolverrUrl = cr.FlareSolverrUrl.Trim();
            if (!string.IsNullOrWhiteSpace(cr.ScraplingUrl)) CrawlerSetting.ScraplingUrl = cr.ScraplingUrl.Trim();
            if (cr.ScraplingWorkers > 0) CrawlerSetting.ScraplingWorkers = cr.ScraplingWorkers;
            if (cr.MagnetSearchConcurrency > 0) CrawlerSetting.MagnetSearchConcurrency = cr.MagnetSearchConcurrency;
            if (cr.MagnetSearchDelayMs >= 0) CrawlerSetting.MagnetSearchDelayMs = cr.MagnetSearchDelayMs;
        }

        // Everything 本地搜索
        if (c.Everything != null)
        {
            CrawlerSetting.EverythingBaseUrl = c.Everything.BaseUrl ?? "";
            if (c.Everything.TargetDrives != null)
                CrawlerSetting.EverythingTargetDrives = c.Everything.TargetDrives
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
            if (c.Everything.TargetFolders != null)
                CrawlerSetting.EverythingTargetFolders = c.Everything.TargetFolders
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
        }

        // 代理（同时应用到 OpenClash 管理与爬虫 ProxySwitchService）
        if (c.Proxy != null)
        {
            CrawlerSetting.ProxyBaseUrl = c.Proxy.Url ?? "";
            CrawlerSetting.ProxyToken = c.Proxy.Token ?? "";
            CrawlerSetting.ProxyGroupName = c.Proxy.GroupName ?? "";
            AppSetting.OpenClashUrl = c.Proxy.Url ?? "";
            AppSetting.OpenClashToken = c.Proxy.Token ?? "";
            AppSetting.OpenClashGroupName = c.Proxy.GroupName ?? "";
        }

        // 鉴权令牌（留空 = 无鉴权）
        if (c.Auth != null) AvPlayerSetting.AuthToken = c.Auth.Token ?? "";

        // 端口（只读展示；写入设置需重启对应服务才重绑）
        if (c.Ports != null)
        {
            if (c.Ports.AvPlayer > 0) AvPlayerSetting.Port = c.Ports.AvPlayer;
            if (c.Ports.Management > 0) ManagementSetting.Port = c.Ports.Management;
            if (c.Ports.Portal > 0) PortalSetting.Port = c.Ports.Portal;
            if (c.Ports.Jellyfin > 0) JellyfinSetting.Port = c.Ports.Jellyfin;
            if (c.Ports.D115 > 0) D115Setting.Port = c.Ports.D115;
        }

        // 忽略文件名前缀
        if (c.Ignore != null && c.Ignore.Prefixes != null)
            SearchSetting.IgnoreFileName = c.Ignore.Prefixes
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();

        // WOL
        if (c.Wol != null)
        {
            CrawlerSetting.WolBroadcast = c.Wol.Broadcast ?? "";
            if (c.Wol.Port > 0) ManagementSetting.WakeOnLanPort = c.Wol.Port;
        }
    }

    private static string BuildRedis(string host, string pwd)
    {
        if (string.IsNullOrWhiteSpace(host)) return "";
        host = host.Trim();
        if (!string.IsNullOrWhiteSpace(pwd) && !host.Contains("password=", StringComparison.OrdinalIgnoreCase))
            return $"{host},password={pwd.Trim()}";
        return host;
    }

    public static (string host, string password) ParseRedis(string conn)
    {
        if (string.IsNullOrWhiteSpace(conn)) return ("", "");
        var parts = conn.Split(',');
        var host = parts.Length > 0 ? parts[0].Trim() : "";
        var pwd = "";
        foreach (var p in parts.Skip(1))
        {
            var kv = p.Split('=', 2);
            if (kv.Length == 2 && kv[0].Trim().Equals("password", StringComparison.OrdinalIgnoreCase))
            {
                pwd = kv[1].Trim();
                break;
            }
        }
        return (host, pwd);
    }
}
