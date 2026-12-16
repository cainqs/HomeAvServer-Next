using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeAvServerLauncher;

/// <summary>
/// 首次启动时在 &lt;dataDir&gt;/config/ 下生成引擎运行配置（appsettings.json / drives-config.json）。
/// 已有配置绝不覆盖；用户之后可以直接改配置或通过 Web UI 修改。
/// </summary>
public static class ConfigGenerator
{
    public static void EnsureConfig(LauncherConfig config, string dataDir, string configDir)
    {
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(Path.Combine(dataDir, "thumbnails"));
        Directory.CreateDirectory(Path.Combine(dataDir, "merge"));
        Directory.CreateDirectory(Path.Combine(dataDir, "playlists"));
        Directory.CreateDirectory(Path.Combine(dataDir, "backups"));
        Directory.CreateDirectory(Path.Combine(dataDir, "uploads"));
        Directory.CreateDirectory(Path.Combine(dataDir, "logs"));

        var appsettingsPath = Path.Combine(configDir, "appsettings.json");
        if (File.Exists(appsettingsPath))
        {
            LauncherLog.Info($"使用已有配置：{appsettingsPath}");
        }
        else
        {
            WriteAppSettings(config, dataDir, appsettingsPath);
            LauncherLog.Info($"已生成默认配置：{appsettingsPath}");
        }

        var drivesPath = Path.Combine(configDir, "drives-config.json");
        if (!File.Exists(drivesPath))
        {
            File.WriteAllText(drivesPath, "[]\n", new UTF8Encoding(false));
            LauncherLog.Info($"已生成驱动器配置：{drivesPath}（可在门户「驱动器」页添加视频目录）");
        }
    }

    private static void WriteAppSettings(LauncherConfig config, string dataDir, string outputPath)
    {
        var templatePath = Path.Combine(AppContext.BaseDirectory, "appsettings.template.json");
        if (!File.Exists(templatePath))
        {
            templatePath = Path.Combine(AppContext.BaseDirectory, "appsettings.example.json");
        }
        if (!File.Exists(templatePath))
            throw new FileNotFoundException($"找不到配置模板 appsettings.template.json（{AppContext.BaseDirectory}）");

        var root = JsonNode.Parse(File.ReadAllText(templatePath, Encoding.UTF8))!.AsObject();

        var app = Obj(root, "App");
        app["OpenClashUrl"] = "";
        app["OpenClashToken"] = "";
        app["OpenClashGroupName"] = "";

        var folders = Obj(root, "Folders");
        folders["FfmpegLocation"] = FindFfmpeg();
        folders["ThumbnailLocation"] = Path.Combine(dataDir, "thumbnails");
        folders["MergeFile"] = Path.Combine(dataDir, "merge");
        folders["PotPlayerLocation"] = "";
        folders["PotPlayerPlayListLocation"] = Path.Combine(dataDir, "playlists");
        folders["PlayerApp"] = OperatingSystem.IsWindows() ? "PotPlayer" : "IINA";
        folders["FfmpegVideoCodec"] = "libx264";
        folders["FfmpegPreset"] = "fast";

        var redis = Obj(root, "Redis");
        var redisAddr = $"127.0.0.1:{config.Redis.Port}";
        redis["ConnectionString"] = redisAddr;

        var management = Obj(root, "Management");
        management["Port"] = config.PortalPort;
        management["Host"] = "127.0.0.1";
        management["ManagedDrives"] = new JsonArray();

        var avPlayer = Obj(root, "AvPlayer");
        avPlayer["Port"] = config.PortalPort;
        avPlayer["Host"] = "127.0.0.1";
        avPlayer["AuthToken"] = "";
        avPlayer["VideoDirectories"] = new JsonArray();

        var portal = Obj(root, "Portal");
        portal["Port"] = config.PortalPort;
        portal["Host"] = "127.0.0.1";

        var jellyfin = Obj(root, "Jellyfin");
        jellyfin["Enabled"] = false;
        jellyfin["Port"] = 3400;
        jellyfin["Host"] = "127.0.0.1";
        jellyfin["Username"] = "";
        jellyfin["Password"] = "";
        jellyfin["AccessToken"] = "";
        jellyfin["AllowNonLan"] = false;

        var crawler = Obj(root, "Crawler");
        crawler["DbHost"] = "127.0.0.1";
        crawler["DbPort"] = config.Postgres.Port;
        crawler["DbUsername"] = config.Postgres.User;
        crawler["DbPassword"] = config.Postgres.Password ?? "";
        crawler["DbDatabase"] = string.IsNullOrWhiteSpace(config.Postgres.Database) ? "javlibrary" : config.Postgres.Database;
        crawler["RedisConnection"] = redisAddr;
        crawler["BarkUrl"] = ResolveBarkUrl(config);
        crawler["BarkKey"] = "";
        crawler["BarkDefaultKey"] = "device1";
        crawler["BarkKeys"] = new JsonObject();
        crawler["EverythingMode"] = "builtin";
        crawler["EverythingBaseUrl"] = "";
        crawler["FetchMode"] = "Builtin";
        crawler["FlareSolverrUrl"] = "";
        crawler["JavLibrarySteps"] = new JsonArray("direct", "fail", "fail");
        crawler["JavBusSteps"] = new JsonArray("direct", "fail", "fail");
        crawler["BuiltinBrowserPath"] = "";
        crawler["BuiltinBrowserHeadless"] = true;
        crawler["BuiltinBrowserTimeoutSeconds"] = 90;
        crawler["BuiltinBrowserConcurrency"] = 2;
        crawler["BuiltinBrowserProfileDir"] = "";
        crawler["CrawlEnabled"] = true;
        crawler["CrawlHours"] = new JsonArray(6, 18);

        var api = Obj(root, "Api");
        api["Mode"] = "local";
        api["RemoteUrl"] = "";

        var d115 = Obj(root, "D115");
        d115["Port"] = 9300;
        d115["OfflineSavePathId"] = "0";
        d115["Enabled"] = true;
        d115["RefreshIntervalMinutes"] = 30;
        d115["ChromePath"] = "";
        d115["UserDataDir"] = "";

        var json = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        File.WriteAllText(outputPath, json + "\n", new UTF8Encoding(false));
    }


    private static string ResolveBarkUrl(LauncherConfig config)
    {
        var bark = config.Bark ?? new BarkServiceConfig();
        if (string.Equals(bark.Mode, "managed", StringComparison.OrdinalIgnoreCase))
            return $"http://127.0.0.1:{(bark.Port > 0 ? bark.Port : 9096)}";
        if (string.Equals(bark.Mode, "public", StringComparison.OrdinalIgnoreCase))
            return "https://api.day.app";
        if (string.Equals(bark.Mode, "external", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(bark.Url))
            return bark.Url.Trim();
        return "";
    }
    private static JsonObject Obj(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing) return existing;
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static string FindFfmpeg()
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_FFMPEG");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var onPath = ProcessHelpers.FindOnPath("ffmpeg");
        if (onPath != null) return onPath;
        foreach (var p in new[] { "/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg" })
            if (File.Exists(p)) return p;
        return "";
    }
}
