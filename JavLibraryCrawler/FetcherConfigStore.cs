using System.Text.Json;

namespace JavLibraryCrawler;

/// <summary>
/// 抓取方式（Builtin，兼容读取旧 fetcher-config.json）的运行时持久化层。
/// 持久化到二进制旁的 fetcher-config.json；由它覆盖 appsettings 的 Crawler:FetchMode 默认值，
/// 管理页面（仪表盘「抓取方式」卡片）通过 /api/fetcher-config 读写。
/// 仿 Managers/Settings/DriveConfigStore.cs 模式（运行时配置不进代码库）。
/// </summary>
public static class FetcherConfigStore
{
    private static string _configPath = Path.Combine(AppContext.BaseDirectory, "fetcher-config.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>fetcher-config.json 的完整路径（仅用于前端显示/调试）。</summary>
    public static string ConfigFilePath => _configPath;

    /// <summary>
    /// 加载抓取方式到 <see cref="CrawlerSetting.FetchMode"/>；文件不存在时落盘默认值，
    /// 让 fetcher-config.json 在首次部署立即生成。文件损坏时忽略，回退到 appsettings/默认值。
    /// </summary>
    public static void Load(string basePath)
    {
        _configPath = Path.Combine(basePath, "fetcher-config.json");

        if (File.Exists(_configPath))
        {
            try
            {
                var json = File.ReadAllText(_configPath);
                var data = JsonSerializer.Deserialize<FetcherConfigData>(json, JsonOptions);
                if (data != null && Enum.IsDefined(typeof(CrawlerFetchMode), data.FetchMode))
                {
                    CrawlerSetting.FetchMode = data.FetchMode;
                    return;
                }
            }
            catch
            {
                // 配置损坏就忽略，下次 Save 时重建
            }
        }

        Persist();
    }

    /// <summary>保存抓取方式：更新静态字段 + 写文件。</summary>
    public static void Save(CrawlerFetchMode mode)
    {
        CrawlerSetting.FetchMode = mode;
        Persist();
    }

    private static void Persist()
    {
        var json = JsonSerializer.Serialize(
            new FetcherConfigData { FetchMode = CrawlerSetting.FetchMode }, JsonOptions);
        File.WriteAllText(_configPath, json);
    }
}

/// <summary>fetcher-config.json 的数据结构。</summary>
public class FetcherConfigData
{
    public CrawlerFetchMode FetchMode { get; set; }
}
