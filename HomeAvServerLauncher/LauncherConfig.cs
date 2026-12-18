using System.Text.Json;

namespace HomeAvServerLauncher;

/// <summary>启动器持久化配置（&lt;dataDir&gt;/launcher.json）。</summary>
public class LauncherConfig
{
    /// <summary>server = 本机运行服务；client = 连接外部服务器。</summary>
    public string Mode { get; set; } = "server";

    /// <summary>client 模式下的远端地址，例如 http://<server-ip>:3000。</summary>
    public string ServerUrl { get; set; } = "";

    public string DataDir { get; set; } = "";
    /// <summary>统一应用端口：门户 + 管理 API + AvPlayer(/av) 共用（原 portal/management/avplayer 三端口已合并）。</summary>
    public int PortalPort { get; set; } = 3000;
    public bool OpenBrowser { get; set; } = true;

    /// <summary>Headless 引擎路径（可执行文件或 .dll）；留空则自动在安装目录/环境变量中查找。</summary>
    public string EnginePath { get; set; } = "";

    public ManagedServiceConfig Postgres { get; set; } = new()
    {
        Mode = "managed",
        Port = 9097,
        User = "homeav",
        Password = "",
        Database = "javlibrary"
    };

    public ManagedServiceConfig Redis { get; set; } = new()
    {
        Mode = "managed",
        Port = 9098
    };

    /// <summary>
    /// Bark 推送服务：managed = 拉起随包 bark-server 二进制（runtime/bark-server，无需 Docker）；
    /// public = 使用 Bark 官方公共服务器 https://api.day.app；external = 使用 URL 指定的自建/他人服务器；disabled = 不配置。
    /// </summary>
    public BarkServiceConfig Bark { get; set; } = new();
}

public class BarkServiceConfig
{
    /// <summary>managed | public | external | disabled</summary>
    public string Mode { get; set; } = "managed";
    /// <summary>随包 bark-server 监听地址：默认 127.0.0.1 仅本机；配置中心开启「对外提供服务」时由服务端写入 0.0.0.0</summary>
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 9096;
    /// <summary>bark-server 可执行文件所在目录；留空自动查找 runtime/bark-server 或 PATH。</summary>
    public string BinDir { get; set; } = "";
    public string DataDir { get; set; } = "";
    /// <summary>external 模式的服务器地址（如 http://<bark-host>:9096 或 https://api.day.app）。</summary>
    public string Url { get; set; } = "";
}

public class ManagedServiceConfig
{
    /// <summary>managed = 由启动器拉起本机进程；external = 不拉起，使用 appsettings.json 中已有配置。</summary>
    public string Mode { get; set; } = "managed";

    /// <summary>可执行文件目录（含 initdb/postgres/pg_ctl 或 redis-server/valkey-server）；留空自动查找。</summary>
    public string BinDir { get; set; } = "";

    public int Port { get; set; }
    public string User { get; set; } = "homeav";
    public string Password { get; set; } = "";
    public string Database { get; set; } = "javlibrary";
    public string DataDir { get; set; } = "";
}

public static class LauncherConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string ConfigPath(string dataDir) => Path.Combine(dataDir, "launcher.json");

    public static LauncherConfig Load(string dataDir, out bool existed)
    {
        var path = ConfigPath(dataDir);
        existed = File.Exists(path);
        if (!existed) return new LauncherConfig { DataDir = dataDir };
        try
        {
            var cfg = JsonSerializer.Deserialize<LauncherConfig>(File.ReadAllText(path), JsonOptions) ?? new LauncherConfig();
            if (cfg.Postgres == null) cfg.Postgres = new ManagedServiceConfig { Port = 9097, User = "homeav", Database = "javlibrary" };
            if (cfg.Redis == null) cfg.Redis = new ManagedServiceConfig { Port = 9098 };
            if (cfg.Bark == null) cfg.Bark = new BarkServiceConfig();
            cfg.DataDir = dataDir;
            return cfg;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"launcher.json 解析失败：{ex.Message}", ex);
        }
    }

    public static void Save(LauncherConfig cfg)
    {
        Directory.CreateDirectory(cfg.DataDir);
        File.WriteAllText(ConfigPath(cfg.DataDir), JsonSerializer.Serialize(cfg, JsonOptions));
    }

    public static string DefaultDataDir()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeAvServer");
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "HomeAvServer");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "HomeAvServer");
    }
}
