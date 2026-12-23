using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using JavLibraryCrawler;
using JavLibraryCrawler.Services;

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
    /// <summary>旧 WOL 配置（兼容保留）：仅作为 Power 段 Broadcast / WolPort 为空 / 0 时的回退。</summary>
    public WolSection Wol { get; set; }
    /// <summary>远程电源 / Windows 主机在线状态配置；缺失段时默认关闭。</summary>
    public PowerSection Power { get; set; } = new();
    /// <summary>文件控制功能开关（清理/重命名/保留/去重等修改文件操作）。缺失时默认关闭。</summary>
    public FileControlSection FileControl { get; set; } = new();
    /// <summary>服务端本地小模型（重命名兜底）；缺失段时不启用。</summary>
    public SmallModelSection SmallModel { get; set; } = new();
    /// <summary>显示器输入源切换时同步切换 Logitech 鼠标/键盘通道；缺失段时默认关闭。</summary>
    public InputSyncSection InputSync { get; set; } = new();

    public sealed class InputSyncSection
    {
        public bool Enabled { get; set; } = false;
        public string MouseModel { get; set; } = "mx_master_3";
        public string KeyboardModel { get; set; } = "mx_keys";
        public Dictionary<string, InputSyncMappingSection> Mappings { get; set; } = new();
    }

    public sealed class InputSyncMappingSection
    {
        public int MouseChannel { get; set; } = 0;
        public int KeyboardChannel { get; set; } = 0;
    }

    public sealed class SmallModelSection
    {
        public bool Enabled { get; set; } = false;
        /// <summary>OpenAI 兼容端点或 Ollama 端点，例如 http://127.0.0.1:11434/v1/chat/completions</summary>
        public string Url { get; set; } = "";
        public string Model { get; set; } = "avsub:qwen2.5-14b";
    }

    public sealed class CrawlerSection
    {
        public string FetchMode { get; set; } = "Builtin";
        // FlareSolverr 组件地址（如 http://127.0.0.1:9099/v1 或局域网 Docker 实例）；留空 = 未配置组件
        public string FlareSolverrUrl { get; set; }
        // 每个来源 3 个优先级步骤：direct / flaresolverr / fail；缺失 = direct → fail → fail（仅直连）
        public List<string> JavLibrarySteps { get; set; }
        public List<string> JavBusSteps { get; set; }
        public int MagnetSearchConcurrency { get; set; } = 2;
        public int MagnetSearchDelayMs { get; set; } = 2000;
        // 自建抓取：本机无头浏览器（Chrome/Edge/Chromium，经 CDP 驱动）
        public string BuiltinBrowserPath { get; set; } = "";
        public bool BuiltinBrowserHeadless { get; set; } = true;
        public int BuiltinBrowserTimeoutSeconds { get; set; } = 90;
        public int BuiltinBrowserConcurrency { get; set; } = 2;
        public string BuiltinBrowserProfileDir { get; set; } = "";
    }

    public sealed class EverythingSection
    {
        /// <summary>搜索模式：builtin（服务端文件系统扫描，跨平台）/ everything（Everything HTTP，Windows 可选）；null/空 = 自动。</summary>
        public string Mode { get; set; }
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

    /// <summary>旧 WOL 段（兼容保留）；新配置请使用 <see cref="PowerSection"/>。</summary>
    public sealed class WolSection
    {
        public string Broadcast { get; set; } = "";
        public int Port { get; set; } = 30000;
    }

    /// <summary>远程电源控制（WOL 开机 + 在线状态检测 + SSH 关机/重启）；配置由 PowerControlService 唯一消费。</summary>
    public sealed class PowerSection
    {
        public bool Enabled { get; set; } = false;
        public string Name { get; set; } = "Windows 主机";
        public string MacAddress { get; set; } = "";
        /// <summary>WOL 广播地址；留空回退到旧 Wol.Broadcast。</summary>
        public string Broadcast { get; set; } = "";
        /// <summary>WOL 端口；0 = 回退到旧 Wol.Port。</summary>
        public int WolPort { get; set; } = 0;
        public string CheckHost { get; set; } = "";
        public int CheckPort { get; set; } = 445;
        /// <summary>SSH 目标（~/.ssh/config 别名或 user@host）。</summary>
        public string ShutdownSshTarget { get; set; } = "";
        public int ShutdownSshPort { get; set; } = 22;
        public string ShutdownCommand { get; set; } = "shutdown /s /f /t 5";
        public string RebootCommand { get; set; } = "shutdown /r /t 5";
        public string SshKeyPath { get; set; } = "";
        /// <summary>定时 AV 文件索引同步发现主机离线时是否自动 WOL 并等待上线（默认关闭）。</summary>
        public bool AutoWakeOnSync { get; set; } = false;
    }

    public sealed class FileControlSection
    {
        /// <summary>服务器默认关闭；关闭后所带 Web 端与连接的客户端均不提供修改文件功能。</summary>
        public bool Enabled { get; set; } = false;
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
        /// <summary>随包 Bark 服务是否允许局域网访问（对外提供服务）。</summary>
        public bool ExternalAccess { get; set; } = false;
        /// <summary>随包 Bark 服务端口（0 = 沿用启动器配置/9096）。</summary>
        public int Port { get; set; } = 0;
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
            Bark = BuildBarkSnapshot(),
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
                FetchMode = "Builtin",
                FlareSolverrUrl = CrawlerSetting.FlareSolverrUrl ?? "",
                JavLibrarySteps = AppConfig.SourceFetchStepsToStringList(CrawlerSetting.JavLibrarySteps),
                JavBusSteps = AppConfig.SourceFetchStepsToStringList(CrawlerSetting.JavBusSteps),
                MagnetSearchConcurrency = CrawlerSetting.MagnetSearchConcurrency,
                MagnetSearchDelayMs = CrawlerSetting.MagnetSearchDelayMs,
                BuiltinBrowserPath = CrawlerSetting.BuiltinBrowserPath ?? "",
                BuiltinBrowserHeadless = CrawlerSetting.BuiltinBrowserHeadless,
                BuiltinBrowserTimeoutSeconds = CrawlerSetting.BuiltinBrowserTimeoutSeconds,
                BuiltinBrowserConcurrency = CrawlerSetting.BuiltinBrowserConcurrency,
                BuiltinBrowserProfileDir = CrawlerSetting.BuiltinBrowserProfileDir ?? ""
            },
            Everything = new()
            {
                Mode = CrawlerSetting.EverythingMode ?? "",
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
            Wol = new() { Broadcast = CrawlerSetting.WolBroadcast ?? "", Port = ManagementSetting.WakeOnLanPort },
            Power = new()
            {
                Enabled = PowerSetting.Enabled,
                Name = string.IsNullOrWhiteSpace(PowerSetting.Name) ? "Windows 主机" : PowerSetting.Name,
                MacAddress = PowerSetting.MacAddress ?? "",
                Broadcast = PowerSetting.Broadcast ?? "",
                WolPort = PowerSetting.WolPort,
                CheckHost = PowerSetting.CheckHost ?? "",
                CheckPort = PowerSetting.CheckPort,
                ShutdownSshTarget = PowerSetting.ShutdownSshTarget ?? "",
                ShutdownSshPort = PowerSetting.ShutdownSshPort,
                ShutdownCommand = PowerSetting.ShutdownCommand ?? "",
                RebootCommand = PowerSetting.RebootCommand ?? "",
                SshKeyPath = PowerSetting.SshKeyPath ?? "",
                AutoWakeOnSync = PowerSetting.AutoWakeOnSync
            },
            FileControl = new() { Enabled = ManagementSetting.FileControlEnabled },
            SmallModel = new() { Enabled = SmallModelSetting.Enabled, Url = SmallModelSetting.Url ?? "", Model = SmallModelSetting.Model ?? "avsub:qwen2.5-14b" },
            InputSync = new()
            {
                Enabled = InputSyncSetting.Enabled,
                MouseModel = InputSyncSetting.MouseModel ?? "mx_master_3",
                KeyboardModel = InputSyncSetting.KeyboardModel ?? "mx_keys",
                Mappings = InputSyncSetting.Mappings.ToDictionary(kv => kv.Key, kv => new RuntimeConfigSnapshot.InputSyncMappingSection
                {
                    MouseChannel = kv.Value.MouseChannel,
                    KeyboardChannel = kv.Value.KeyboardChannel
                }, StringComparer.OrdinalIgnoreCase)
            }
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
        // Next 强制使用本应用自带的本机 PostgreSQL / Redis：忽略 runtime-config 中的 Database/Redis 段
        // （外部数据库/Redis 配置不再生效；真实连接由宿主统一设置为本机 127.0.0.1 的托管实例）。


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
        if (c.Bark != null && c.Bark.Port > 0)
            SyncLauncherBark(c.Bark);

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
            CrawlerSetting.FetchMode = CrawlerFetchMode.Builtin;
            try { FetcherConfigStore.Save(CrawlerFetchMode.Builtin); } catch { }
            if (cr.FlareSolverrUrl != null) CrawlerSetting.FlareSolverrUrl = cr.FlareSolverrUrl.Trim();
            if (cr.JavLibrarySteps != null)
                CrawlerSetting.JavLibrarySteps = AppConfig.ParseSourceFetchSteps(cr.JavLibrarySteps);
            if (cr.JavBusSteps != null)
                CrawlerSetting.JavBusSteps = AppConfig.ParseSourceFetchSteps(cr.JavBusSteps);
            if (cr.MagnetSearchConcurrency > 0) CrawlerSetting.MagnetSearchConcurrency = cr.MagnetSearchConcurrency;
            if (cr.MagnetSearchDelayMs >= 0) CrawlerSetting.MagnetSearchDelayMs = cr.MagnetSearchDelayMs;
            CrawlerSetting.BuiltinBrowserPath = (cr.BuiltinBrowserPath ?? "").Trim();
            CrawlerSetting.BuiltinBrowserHeadless = cr.BuiltinBrowserHeadless;
            if (cr.BuiltinBrowserTimeoutSeconds > 0) CrawlerSetting.BuiltinBrowserTimeoutSeconds = cr.BuiltinBrowserTimeoutSeconds;
            if (cr.BuiltinBrowserConcurrency > 0) CrawlerSetting.BuiltinBrowserConcurrency = cr.BuiltinBrowserConcurrency;
            CrawlerSetting.BuiltinBrowserProfileDir = (cr.BuiltinBrowserProfileDir ?? "").Trim();
        }

        // Everything 本地搜索
        if (c.Everything != null)
        {
            if (c.Everything.Mode != null) CrawlerSetting.EverythingMode = c.Everything.Mode.Trim().ToLowerInvariant();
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

        // 端口（统一应用端口：门户/管理 API/AvPlayer 共用；写入设置需重启才重绑）
        if (c.Ports != null)
        {
            if (c.Ports.Portal > 0)
            {
                PortalSetting.Port = c.Ports.Portal;
                ManagementSetting.Port = c.Ports.Portal;
                AvPlayerSetting.Port = c.Ports.Portal;
            }
            else if (c.Ports.Management > 0)
            {
                var unified = c.Ports.Management;
                PortalSetting.Port = unified;
                ManagementSetting.Port = unified;
                AvPlayerSetting.Port = unified;
            }
            if (c.Ports.Jellyfin > 0) JellyfinSetting.Port = c.Ports.Jellyfin;
            if (c.Ports.D115 > 0) D115Setting.Port = c.Ports.D115;
        }

        // 忽略文件名前缀
        if (c.Ignore != null && c.Ignore.Prefixes != null)
            SearchSetting.IgnoreFileName = c.Ignore.Prefixes
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();

        // WOL（兼容旧配置：仅作 Power 段 Broadcast/WolPort 的回退，不再有独立的 WOL 实现）
        if (c.Wol != null)
        {
            CrawlerSetting.WolBroadcast = c.Wol.Broadcast ?? "";
            if (c.Wol.Port > 0) ManagementSetting.WakeOnLanPort = c.Wol.Port;
        }

        // 远程电源（统一由 PowerControlService 消费；缺失段时保持默认关闭）
        if (c.Power != null)
        {
            PowerSetting.Enabled = c.Power.Enabled;
            PowerSetting.Name = string.IsNullOrWhiteSpace(c.Power.Name) ? "Windows 主机" : c.Power.Name.Trim();
            PowerSetting.MacAddress = (c.Power.MacAddress ?? "").Trim();
            PowerSetting.Broadcast = (c.Power.Broadcast ?? "").Trim();
            PowerSetting.WolPort = c.Power.WolPort > 0 ? c.Power.WolPort : 0;
            PowerSetting.CheckHost = (c.Power.CheckHost ?? "").Trim();
            PowerSetting.CheckPort = c.Power.CheckPort > 0 ? c.Power.CheckPort : 445;
            PowerSetting.ShutdownSshTarget = (c.Power.ShutdownSshTarget ?? "").Trim();
            PowerSetting.ShutdownSshPort = c.Power.ShutdownSshPort > 0 ? c.Power.ShutdownSshPort : 22;
            PowerSetting.ShutdownCommand = string.IsNullOrWhiteSpace(c.Power.ShutdownCommand) ? "shutdown /s /f /t 5" : c.Power.ShutdownCommand.Trim();
            PowerSetting.RebootCommand = string.IsNullOrWhiteSpace(c.Power.RebootCommand) ? "shutdown /r /t 5" : c.Power.RebootCommand.Trim();
            PowerSetting.SshKeyPath = (c.Power.SshKeyPath ?? "").Trim();
            PowerSetting.AutoWakeOnSync = c.Power.AutoWakeOnSync;
        }
        // 配置可能改变探测地址/端口，清掉在线状态缓存让下一次查询重新探测
        Managers.Helper.PowerControlService.InvalidateStatusCache();

        // 文件控制功能开关（缺失段时保持默认关闭）
        if (c.FileControl != null)
            ManagementSetting.FileControlEnabled = c.FileControl.Enabled;

        // 本地小模型（缺失段时不启用）
        if (c.SmallModel != null)
        {
            SmallModelSetting.Enabled = c.SmallModel.Enabled;
            SmallModelSetting.Url = (c.SmallModel.Url ?? "").Trim();
            SmallModelSetting.Model = string.IsNullOrWhiteSpace(c.SmallModel.Model) ? "avsub:qwen2.5-14b" : c.SmallModel.Model.Trim();
        }

        // 鼠标/键盘同步切换（缺失段时默认关闭）
        if (c.InputSync != null)
        {
            InputSyncSetting.Enabled = c.InputSync.Enabled;
            InputSyncSetting.MouseModel = string.IsNullOrWhiteSpace(c.InputSync.MouseModel) ? "mx_master_3" : c.InputSync.MouseModel.Trim().ToLowerInvariant();
            InputSyncSetting.KeyboardModel = string.IsNullOrWhiteSpace(c.InputSync.KeyboardModel) ? "mx_keys" : c.InputSync.KeyboardModel.Trim().ToLowerInvariant();
            var maps = new Dictionary<string, InputSyncMapping>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in c.InputSync.Mappings ?? new())
            {
                var key = (kv.Key ?? "").Trim();
                if (key.Length == 0 || kv.Value == null) continue;
                var mc = Math.Clamp(kv.Value.MouseChannel, 0, 3);
                var kc = Math.Clamp(kv.Value.KeyboardChannel, 0, 3);
                if (mc == 0 && kc == 0) continue;
                maps[key] = new InputSyncMapping { MouseChannel = mc, KeyboardChannel = kc };
            }
            InputSyncSetting.Mappings = maps;
        }
    }

    private static RuntimeConfigSnapshot.BarkSection BuildBarkSnapshot()
    {
        var section = new RuntimeConfigSnapshot.BarkSection
        {
            Url = CrawlerSetting.BarkUrl ?? "",
            Key = CrawlerSetting.BarkKey ?? "",
            DefaultKey = string.IsNullOrWhiteSpace(CrawlerSetting.BarkDefaultKey) ? "device1" : CrawlerSetting.BarkDefaultKey,
            Keys = new Dictionary<string, string>(CrawlerSetting.BarkKeys ?? new(StringComparer.OrdinalIgnoreCase)),
            Port = 9096,
            ExternalAccess = false
        };
        try
        {
            var path = ResolveLauncherPath();
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("bark", out var b) && b.ValueKind == JsonValueKind.Object)
                {
                    if (b.TryGetProperty("port", out var p) && p.TryGetInt32(out var port) && port > 0) section.Port = port;
                    if (b.TryGetProperty("host", out var h))
                    {
                        var host = (h.GetString() ?? "").Trim();
                        section.ExternalAccess = host == "0.0.0.0" || host == "::" || host == "*" || host == "[::]";
                    }
                }
            }
        }
        catch { /* 读取启动器配置失败时使用默认展示值 */ }
        return section;
    }

    private static string ResolveLauncherPath()
    {
        var dataDir = Environment.GetEnvironmentVariable("HOMEAV_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir) && !string.IsNullOrWhiteSpace(FilePath))
        {
            var configDir = Path.GetDirectoryName(FilePath);
            dataDir = string.IsNullOrWhiteSpace(configDir) ? "" : Path.GetDirectoryName(configDir);
        }
        return string.IsNullOrWhiteSpace(dataDir) ? "" : Path.Combine(dataDir, "launcher.json");
    }

    /// <summary>把配置中心的随包 Bark 端口/对外访问选项同步写入 launcher.json；启动器监测到变化会自动重启 bark-server。</summary>
    private static void SyncLauncherBark(RuntimeConfigSnapshot.BarkSection b)
    {
        try
        {
            var path = ResolveLauncherPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            JsonObject root;
            if (File.Exists(path))
                root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
            else
                root = new JsonObject();
            var bark = root["bark"] as JsonObject ?? new JsonObject();
            root["bark"] = bark;
            var mode = (bark["mode"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
            if (mode.Length == 0) bark["mode"] = "managed";
            bark["port"] = b.Port > 0 ? b.Port : 9096;
            bark["host"] = b.ExternalAccess ? "0.0.0.0" : "127.0.0.1";
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
        }
        catch { /* 同步启动器配置失败不影响已保存的运行时配置 */ }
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
