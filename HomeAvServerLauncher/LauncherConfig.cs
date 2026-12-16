using System.Text.Json;

namespace HomeAvServerLauncher;

/// <summary>启动器持久化配置（&lt;dataDir&gt;/launcher.json）。</summary>
public class LauncherConfig
{
    /// <summary>server = 本机运行服务；client = 连接外部服务器。</summary>
    public string Mode { get; set; } = "server";

    /// <summary>client 模式下的远端地址，例如 http://<ENGINE_HOST>:3000。</summary>
    public string ServerUrl { get; set; } = "";

    public string DataDir { get; set; } = "";
    public int PortalPort { get; set; } = 3000;
    public int ManagementPort { get; set; } = 3200;
    public int AvPlayerPort { get; set; } = 3100;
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
