using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace HomeAvServerHeadless.ClientFiles;

/// <summary>客户端本机文件索引配置（&lt;client-config&gt;/client-files.json），与服务器配置完全独立。</summary>
public sealed class ClientFilesConfig
{
    /// <summary>builtin = 客户端本机文件系统扫描；everything = 使用本机/局域网 Everything HTTP 索引。</summary>
    public string IndexMode { get; set; } = "builtin";

    /// <summary>Everything HTTP Base URL（仅 everything 模式使用），例如 http://127.0.0.1:61010。</summary>
    public string EverythingBaseUrl { get; set; } = "";

    /// <summary>是否在本机客户端提供文件控制功能（清理/重命名/保留/去重等修改文件操作）。客户端默认开启；
    /// 实际生效还需服务器端文件控制开关也开启。</summary>
    public bool FileControlEnabled { get; set; } = true;
}

public sealed class ClientFilesRuntimeOptions
{
    public int Port { get; set; }
    public string LocalToken { get; set; } = "";
    public string ServerUrl { get; set; } = "";
    public string DataDir { get; set; } = "";
    public string ConfigDir { get; set; } = "";
}

public static class ClientFilesConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string _configDir = "";
    private static ClientFilesConfig _config = new();

    public static string ConfigDir => _configDir;
    public static string ConfigFile => Path.Combine(_configDir, "client-files.json");
    public static ClientFilesConfig Current => _config;

    public static void Initialize(string configDir)
    {
        _configDir = configDir;
        Directory.CreateDirectory(configDir);
        try
        {
            if (File.Exists(ConfigFile))
            {
                var loaded = JsonSerializer.Deserialize<ClientFilesConfig>(File.ReadAllText(ConfigFile), JsonOptions);
                if (loaded != null) _config = Normalize(loaded);
            }
        }
        catch
        {
            _config = new ClientFilesConfig();
        }
    }

    public static ClientFilesConfig Save(ClientFilesConfig cfg)
    {
        var normalized = Normalize(cfg);
        _config = normalized;
        try
        {
            Directory.CreateDirectory(_configDir);
            File.WriteAllText(ConfigFile, JsonSerializer.Serialize(normalized, JsonOptions) + "\n", new UTF8Encoding(false));
        }
        catch { /* 忽略写盘失败（内存已生效） */ }
        return normalized;
    }

    private static ClientFilesConfig Normalize(ClientFilesConfig cfg)
    {
        var mode = (cfg.IndexMode ?? "").Trim().ToLowerInvariant();
        if (mode != "everything") mode = "builtin";
        var baseUrl = (cfg.EverythingBaseUrl ?? "").Trim().TrimEnd('/');
        return new ClientFilesConfig { IndexMode = mode, EverythingBaseUrl = baseUrl, FileControlEnabled = cfg.FileControlEnabled };
    }
}
