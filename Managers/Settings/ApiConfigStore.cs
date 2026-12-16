using System.Text.Json;

namespace Managers.Settings;

/// <summary>
/// WinForms 启动模式（local/remote + 远程 API 地址）的运行时持久化层。
/// 持久化到二进制旁的 api-config.json；作为 appsettings 的 Api:Mode / Api:RemoteUrl 之后
/// 的唯一可运行覆盖来源，让用户在启动弹窗里选过的 remote 地址下次启动自动预填。
/// 仿 FetcherConfigStore / DriveConfigStore 模式（运行时配置不进代码库）。
/// </summary>
public static class ApiConfigStore
{
    private static string _configPath = Path.Combine(AppContext.BaseDirectory, "api-config.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>api-config.json 的完整路径（仅用于调试显示）。</summary>
    public static string ConfigFilePath => _configPath;

    /// <summary>
    /// 加载上次保存的启动模式/远程地址到 <see cref="ApiSetting"/>；文件不存在时落盘默认值，
    /// 让 api-config.json 在首次部署立即生成。文件损坏时忽略，回退到 appsettings/默认值。
    /// </summary>
    public static void Load(string basePath)
    {
        _configPath = Path.Combine(basePath, "api-config.json");

        if (File.Exists(_configPath))
        {
            try
            {
                var json = File.ReadAllText(_configPath);
                var data = JsonSerializer.Deserialize<ApiConfigData>(json, JsonOptions);
                if (data == null) { Persist(); return; }

                if (!string.IsNullOrWhiteSpace(data.Mode)) ApiSetting.Mode = data.Mode;
                if (!string.IsNullOrEmpty(data.RemoteUrl)) ApiSetting.RemoteUrl = data.RemoteUrl;
                return;
            }
            catch
            {
                // 配置损坏就忽略，下次 Save 时重建
            }
        }

        Persist();
    }

    /// <summary>保存启动模式与远程地址：更新静态字段 + 写文件。</summary>
    public static void Save(string mode, string remoteUrl)
    {
        ApiSetting.Mode = mode;
        ApiSetting.RemoteUrl = remoteUrl;
        Persist();
    }

    private static void Persist()
    {
        var json = JsonSerializer.Serialize(
            new ApiConfigData { Mode = ApiSetting.Mode, RemoteUrl = ApiSetting.RemoteUrl }, JsonOptions);
        File.WriteAllText(_configPath, json);
    }
}

/// <summary>api-config.json 的数据结构。</summary>
public class ApiConfigData
{
    public string Mode { get; set; } = "local";
    public string RemoteUrl { get; set; } = "";
}