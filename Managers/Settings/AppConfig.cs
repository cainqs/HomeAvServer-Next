using JavLibraryCrawler;
using Microsoft.Extensions.Configuration;

namespace Managers.Settings;

public static class AppConfig
{
    private static IConfiguration _configuration;

    public static void Initialize(string basePath)
    {
        _configuration = new ConfigurationBuilder()
            .SetBasePath(basePath)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .Build();

        // Load values into static setting classes
        LoadAppSettings();
        LoadFolderSettings();
        LoadRedisSettings();
        LoadSearchSettings();
        LoadAvPlayerSettings();
        LoadJellyfinSettings();
        LoadManagementSettings();
        LoadPortalSettings();
        LoadApiSettings();
        LoadCrawlerSettings();
        LoadD115Settings();
        // 抓取方式运行时配置（fetcher-config.json）在 appsettings 之后加载，作为唯一可运行时的覆盖来源
        FetcherConfigStore.Load(basePath);
        // 启动模式/远程地址运行时配置（api-config.json）：记住用户在启动弹窗里选过的 remote 地址，下次预填
        ApiConfigStore.Load(basePath);
    }

    private static void LoadAppSettings()
    {
        var openClashUrl = _configuration["App:OpenClashUrl"];
        if (!string.IsNullOrEmpty(openClashUrl)) AppSetting.OpenClashUrl = openClashUrl;

        var openClashToken = _configuration["App:OpenClashToken"];
        if (!string.IsNullOrEmpty(openClashToken)) AppSetting.OpenClashToken = openClashToken;

        var openClashGroup = _configuration["App:OpenClashGroupName"];
        if (!string.IsNullOrEmpty(openClashGroup)) AppSetting.OpenClashGroupName = openClashGroup;

        var openClashDirect = _configuration["App:OpenClashDirectNode"];
        if (!string.IsNullOrEmpty(openClashDirect)) AppSetting.OpenClashDirectNode = openClashDirect;

        var openClashFast = _configuration["App:OpenClashFastNodeKeyword"];
        if (!string.IsNullOrEmpty(openClashFast)) AppSetting.OpenClashFastNodeKeyword = openClashFast;
    }

    private static void LoadFolderSettings()
    {
        var ffmpeg = _configuration["Folders:FfmpegLocation"];
        if (!string.IsNullOrEmpty(ffmpeg)) FolderSetting.FfmpegLocation = ffmpeg;

        var thumbnail = _configuration["Folders:ThumbnailLocation"];
        if (!string.IsNullOrEmpty(thumbnail)) FolderSetting.ThumbnailLocation = thumbnail;

        var merge = _configuration["Folders:MergeFile"];
        if (!string.IsNullOrEmpty(merge)) FolderSetting.MergeFile = merge;

        var potplayer = _configuration["Folders:PotPlayerLocation"];
        if (!string.IsNullOrEmpty(potplayer)) FolderSetting.PotPlayerLocation = potplayer;

        var playlist = _configuration["Folders:PotPlayerPlayListLocation"];
        if (!string.IsNullOrEmpty(playlist)) FolderSetting.PotPlayerPlayListLocation = playlist;

        var playerApp = _configuration["Folders:PlayerApp"];
        if (!string.IsNullOrEmpty(playerApp)) FolderSetting.PlayerApp = playerApp;

        var codec = _configuration["Folders:FfmpegVideoCodec"];
        if (!string.IsNullOrEmpty(codec)) FolderSetting.FfmpegVideoCodec = codec;

        var preset = _configuration["Folders:FfmpegPreset"];
        if (!string.IsNullOrEmpty(preset)) FolderSetting.FfmpegPreset = preset;

        // 文件夹名（组织目录的命名约定）
        var names = _configuration.GetSection("Folders:Names");
        var removeFolder = names["RemoveFolder"];
        if (!string.IsNullOrEmpty(removeFolder)) FolderSetting.RemoveFolder = removeFolder;
        var renamed = names["Renamed"];
        if (!string.IsNullOrEmpty(renamed)) FolderSetting.RenamedFolder = renamed;
        var needToMerge = names["NeedToMerge"];
        if (!string.IsNullOrEmpty(needToMerge)) FolderSetting.NeedToMerge = needToMerge;
        var okToUpload = names["OkToUpload"];
        if (!string.IsNullOrEmpty(okToUpload)) FolderSetting.OkToUpload = okToUpload;
        var fin = names["Fin"];
        if (!string.IsNullOrEmpty(fin)) FolderSetting.Fin = fin;
        var keep = names["Keep"];
        if (!string.IsNullOrEmpty(keep)) FolderSetting.Keep = keep;
        var notFound = names["NotFound"];
        if (!string.IsNullOrEmpty(notFound)) FolderSetting.NotFound = notFound;
        var temp = names["Temp"];
        if (!string.IsNullOrEmpty(temp)) FolderSetting.Temp = temp;
        var vr = names["VR"];
        if (!string.IsNullOrEmpty(vr)) FolderSetting.VR = vr;
        var us = names["US"];
        if (!string.IsNullOrEmpty(us)) FolderSetting.US = us;
        var uncensored = names["Uncensored"];
        if (!string.IsNullOrEmpty(uncensored)) FolderSetting.Uncensored = uncensored;
    }

    private static void LoadRedisSettings()
    {
        var conn = _configuration["Redis:ConnectionString"];
        if (!string.IsNullOrEmpty(conn)) RedisSetting.ConnectionString = conn;
    }

    private static void LoadSearchSettings()
    {
        var patterns = _configuration.GetSection("Search:IgnoreFileNamePatterns").Get<List<string>>();
        if (patterns != null && patterns.Count > 0) SearchSetting.IgnoreFileName = patterns;
    }

    private static void LoadAvPlayerSettings()
    {
        var port = _configuration["AvPlayer:Port"];
        if (!string.IsNullOrEmpty(port) && int.TryParse(port, out var p)) AvPlayerSetting.Port = p;

        var host = _configuration["AvPlayer:Host"];
        if (!string.IsNullOrEmpty(host)) AvPlayerSetting.Host = host;

        var token = _configuration["AvPlayer:AuthToken"];
        if (!string.IsNullOrEmpty(token)) AvPlayerSetting.AuthToken = token;

        var interval = _configuration["AvPlayer:ScanIntervalSeconds"];
        if (!string.IsNullOrEmpty(interval) && int.TryParse(interval, out var s)) AvPlayerSetting.ScanIntervalSeconds = s;

        var dirs = _configuration.GetSection("AvPlayer:VideoDirectories").Get<List<AvPlayerDirectory>>();
        if (dirs != null && dirs.Count > 0) AvPlayerSetting.VideoDirectories = dirs;
    }

    private static void LoadJellyfinSettings()
    {
        var enabled = _configuration["Jellyfin:Enabled"];
        if (!string.IsNullOrEmpty(enabled) && bool.TryParse(enabled, out var en)) JellyfinSetting.Enabled = en;

        var port = _configuration["Jellyfin:Port"];
        if (!string.IsNullOrEmpty(port) && int.TryParse(port, out var p) && p > 0 && p <= 65535) JellyfinSetting.Port = p;

        var host = _configuration["Jellyfin:Host"];
        if (!string.IsNullOrEmpty(host)) JellyfinSetting.Host = host;

        var user = _configuration["Jellyfin:Username"];
        if (!string.IsNullOrEmpty(user)) JellyfinSetting.Username = user;

        var pass = _configuration["Jellyfin:Password"];
        if (!string.IsNullOrEmpty(pass)) JellyfinSetting.Password = pass;

        var token = _configuration["Jellyfin:AccessToken"];
        if (!string.IsNullOrEmpty(token)) JellyfinSetting.AccessToken = token;

        var allowNonLan = _configuration["Jellyfin:AllowNonLan"];
        if (!string.IsNullOrEmpty(allowNonLan) && bool.TryParse(allowNonLan, out var anl)) JellyfinSetting.AllowNonLan = anl;

        var serverName = _configuration["Jellyfin:ServerName"];
        if (!string.IsNullOrEmpty(serverName)) JellyfinSetting.ServerName = serverName;

        var libraryName = _configuration["Jellyfin:LibraryName"];
        if (!string.IsNullOrEmpty(libraryName)) JellyfinSetting.LibraryName = libraryName;

        var scanInterval = _configuration["Jellyfin:ScanIntervalSeconds"];
        if (!string.IsNullOrEmpty(scanInterval) && int.TryParse(scanInterval, out var si)) JellyfinSetting.ScanIntervalSeconds = si;

        var metaRefresh = _configuration["Jellyfin:MetadataRefreshMinutes"];
        if (!string.IsNullOrEmpty(metaRefresh) && int.TryParse(metaRefresh, out var mr)) JellyfinSetting.MetadataRefreshMinutes = mr;

        var limitDefault = _configuration["Jellyfin:ItemLimitDefault"];
        if (!string.IsNullOrEmpty(limitDefault) && int.TryParse(limitDefault, out var ld)) JellyfinSetting.ItemLimitDefault = ld;

        var limitMax = _configuration["Jellyfin:ItemLimitMax"];
        if (!string.IsNullOrEmpty(limitMax) && int.TryParse(limitMax, out var lm)) JellyfinSetting.ItemLimitMax = lm;

        var dirs = _configuration.GetSection("Jellyfin:Directories").GetChildren()
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();
        if (dirs.Count > 0) JellyfinSetting.Directories = dirs;
    }

    private static void LoadManagementSettings()
    {
        var port = _configuration["Management:Port"];
        if (!string.IsNullOrEmpty(port) && int.TryParse(port, out var p)) ManagementSetting.Port = p;

        var host = _configuration["Management:Host"];
        if (!string.IsNullOrEmpty(host)) ManagementSetting.Host = host;

        var size = _configuration["Management:RemoveFolderSizeGB"];
        if (!string.IsNullOrEmpty(size) && decimal.TryParse(size, out var s)) ManagementSetting.RemoveFolderSizeGB = s;

        var playRecentSize = _configuration["Management:PlayRecentSizeGB"];
        if (!string.IsNullOrEmpty(playRecentSize) && decimal.TryParse(playRecentSize, out var prs)) ManagementSetting.PlayRecentSizeGB = prs;

        var wolPort = _configuration["Management:WakeOnLanPort"];
        if (!string.IsNullOrEmpty(wolPort) && int.TryParse(wolPort, out var wp)) ManagementSetting.WakeOnLanPort = wp;

        var drives = _configuration.GetSection("Management:ManagedDrives").Get<List<string>>();
        if (drives != null && drives.Count > 0) ManagementSetting.ManagedDrives = drives;

        // 挂载点目录：优先显式配置 Management:MountRoot，否则从 ManagedDrives 推导公共父目录。
        var mountRoot = _configuration["Management:MountRoot"];
        if (!string.IsNullOrWhiteSpace(mountRoot))
        {
            ManagementSetting.MountRoot = mountRoot;
        }
        else if (drives != null && drives.Count > 0)
        {
            ManagementSetting.MountRoot = GetCommonParent(drives);
        }
    }

    /// <summary>求一组路径的公共父目录；跨盘（如 Windows C:\ 与 D:\）返回 null。</summary>
    private static string? GetCommonParent(IEnumerable<string> paths)
    {
        var full = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.GetFullPath(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).TrimEnd(':')))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (full.Count == 0) return null;

        var parent = Directory.GetParent(full[0])?.FullName;
        while (!string.IsNullOrEmpty(parent))
        {
            if (full.All(p =>
                    p.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                return parent;
            }
            parent = Directory.GetParent(parent)?.FullName;
        }
        return null;
    }

    private static void LoadPortalSettings()
    {
        var port = _configuration["Portal:Port"];
        if (!string.IsNullOrEmpty(port) && int.TryParse(port, out var p)) PortalSetting.Port = p;

        var host = _configuration["Portal:Host"];
        if (!string.IsNullOrEmpty(host)) PortalSetting.Host = host;
    }

    private static void LoadApiSettings()
    {
        var mode = _configuration["Api:Mode"];
        if (!string.IsNullOrEmpty(mode)) ApiSetting.Mode = mode;

        var remoteUrl = _configuration["Api:RemoteUrl"];
        if (!string.IsNullOrEmpty(remoteUrl)) ApiSetting.RemoteUrl = remoteUrl;
    }

    private static void LoadCrawlerSettings()
    {
        var dbHost = _configuration["Crawler:DbHost"];
        if (!string.IsNullOrEmpty(dbHost)) CrawlerSetting.DbHost = dbHost;

        var dbPort = _configuration["Crawler:DbPort"];
        if (!string.IsNullOrEmpty(dbPort) && int.TryParse(dbPort, out var dp)) CrawlerSetting.DbPort = dp;

        var dbUser = _configuration["Crawler:DbUsername"];
        if (!string.IsNullOrEmpty(dbUser)) CrawlerSetting.DbUsername = dbUser;

        var dbPass = _configuration["Crawler:DbPassword"];
        if (!string.IsNullOrEmpty(dbPass)) CrawlerSetting.DbPassword = dbPass;

        var dbDb = _configuration["Crawler:DbDatabase"];
        if (!string.IsNullOrEmpty(dbDb)) CrawlerSetting.DbDatabase = dbDb;

        var redis = _configuration["Crawler:RedisConnection"];
        if (!string.IsNullOrEmpty(redis)) CrawlerSetting.RedisConnection = redis;

        var barkUrl = _configuration["Crawler:BarkUrl"];
        if (!string.IsNullOrEmpty(barkUrl)) CrawlerSetting.BarkUrl = barkUrl;

        var barkDefaultKey = _configuration["Crawler:BarkDefaultKey"];
        if (!string.IsNullOrWhiteSpace(barkDefaultKey)) CrawlerSetting.BarkDefaultKey = barkDefaultKey.Trim();

        var barkKeys = _configuration.GetSection("Crawler:BarkKeys").Get<Dictionary<string, string>>();
        if (barkKeys != null && barkKeys.Count > 0)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in barkKeys)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    dict[kv.Key.Trim()] = kv.Value.Trim();
            }
            if (dict.Count > 0) CrawlerSetting.BarkKeys = dict;
        }

        // 旧配置兼容：单一 BarkKey 映射到默认目标（BarkDefaultKey，默认 device1）；
        // 若 Crawler:BarkKeys 已给出默认目标的 key，则以 BarkKeys 为准。
        var barkKey = _configuration["Crawler:BarkKey"];
        if (!string.IsNullOrEmpty(barkKey) && !CrawlerSetting.BarkKeys.ContainsKey(CrawlerSetting.BarkDefaultKey ?? "device1"))
            CrawlerSetting.BarkKey = barkKey;

        var evUrl = _configuration["Crawler:EverythingBaseUrl"];
        if (!string.IsNullOrEmpty(evUrl)) CrawlerSetting.EverythingBaseUrl = evUrl;

        var evDrives = _configuration.GetSection("Crawler:EverythingTargetDrives").Get<List<string>>();
        if (evDrives != null && evDrives.Count > 0) CrawlerSetting.EverythingTargetDrives = evDrives;

        var evFolders = _configuration.GetSection("Crawler:EverythingTargetFolders").Get<List<string>>();
        if (evFolders != null && evFolders.Count > 0) CrawlerSetting.EverythingTargetFolders = evFolders;

        var proxyUrl = _configuration["Crawler:ProxyBaseUrl"];
        if (!string.IsNullOrEmpty(proxyUrl)) CrawlerSetting.ProxyBaseUrl = proxyUrl;

        var proxyToken = _configuration["Crawler:ProxyToken"];
        if (!string.IsNullOrEmpty(proxyToken)) CrawlerSetting.ProxyToken = proxyToken;

        var proxyGroup = _configuration["Crawler:ProxyGroupName"];
        if (!string.IsNullOrEmpty(proxyGroup)) CrawlerSetting.ProxyGroupName = proxyGroup;

        var wol = _configuration["Crawler:WolBroadcast"];
        if (!string.IsNullOrEmpty(wol)) CrawlerSetting.WolBroadcast = wol;

        var fetchMode = _configuration["Crawler:FetchMode"];
        if (Enum.TryParse<CrawlerFetchMode>(fetchMode, ignoreCase: true, out var mode))
        {
            CrawlerSetting.FetchMode = mode;
        }

        var scraplingUrl = _configuration["Crawler:ScraplingUrl"];
        if (!string.IsNullOrEmpty(scraplingUrl)) CrawlerSetting.ScraplingUrl = scraplingUrl;

        var flareSolverrUrl = _configuration["Crawler:FlareSolverrUrl"];
        if (!string.IsNullOrEmpty(flareSolverrUrl)) CrawlerSetting.FlareSolverrUrl = flareSolverrUrl;

        var scraplingWorkers = _configuration["Crawler:ScraplingWorkers"];
        if (!string.IsNullOrEmpty(scraplingWorkers) && int.TryParse(scraplingWorkers, out var workers) && workers >= 1)
        {
            CrawlerSetting.ScraplingWorkers = workers;
        }

        var magnetConcurrency = _configuration["Crawler:MagnetSearchConcurrency"];
        if (!string.IsNullOrEmpty(magnetConcurrency) && int.TryParse(magnetConcurrency, out var mc) && mc >= 1)
        {
            CrawlerSetting.MagnetSearchConcurrency = mc;
        }

        var magnetDelay = _configuration["Crawler:MagnetSearchDelayMs"];
        if (!string.IsNullOrEmpty(magnetDelay) && int.TryParse(magnetDelay, out var md) && md >= 0)
        {
            CrawlerSetting.MagnetSearchDelayMs = md;
        }

        // 多来源：启用的来源有序清单（顺序即查询偏好）
        var enabledSources = _configuration.GetSection("Crawler:EnabledSources").Get<List<string>>();
        if (enabledSources is { Count: > 0 })
        {
            CrawlerSetting.EnabledSources = enabledSources;
        }

        // 各来源页游页数预算（job/main 路径）
        var pageBudgets = _configuration.GetSection("Crawler:PageBudgets").Get<Dictionary<string, int>>();
        if (pageBudgets is { Count: > 0 })
        {
            CrawlerSetting.PageBudgets = pageBudgets;
        }
    }

    private static void LoadD115Settings()
    {
        var port = _configuration["D115:Port"];
        if (!string.IsNullOrEmpty(port) && int.TryParse(port, out var p)) D115Setting.Port = p;

        var savePath = _configuration["D115:OfflineSavePathId"];
        if (!string.IsNullOrWhiteSpace(savePath)) D115Setting.OfflineSavePathId = savePath;

        var enabled = _configuration["D115:Enabled"];
        if (!string.IsNullOrEmpty(enabled) && bool.TryParse(enabled, out var e)) D115Setting.Enabled = e;

        var interval = _configuration["D115:RefreshIntervalMinutes"];
        if (!string.IsNullOrEmpty(interval) && int.TryParse(interval, out var mins) && mins >= 1) D115Setting.RefreshIntervalMinutes = mins;

        var chrome = _configuration["D115:ChromePath"];
        if (!string.IsNullOrWhiteSpace(chrome)) D115Setting.ChromePath = chrome;

        var udd = _configuration["D115:UserDataDir"];
        if (!string.IsNullOrWhiteSpace(udd)) D115Setting.UserDataDir = udd;

        // 兼容旧配置键（2026-11 曾用 AutomationUserDataDir）
        var legacy = _configuration["D115:AutomationUserDataDir"];
        if (!string.IsNullOrWhiteSpace(legacy) && string.IsNullOrWhiteSpace(D115Setting.UserDataDir)) D115Setting.UserDataDir = legacy;
    }
}
