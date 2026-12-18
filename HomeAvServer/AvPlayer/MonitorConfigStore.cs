using System.Text.Json;
using System.Text.Json.Serialization;
using Managers.Settings;

namespace HomeAvServer.AvPlayer;

/// <summary>显示器配置文件（config/monitor-config.json）根结构。用户可按自己的显示器修改。</summary>
public sealed class MonitorConfigFile
{
    public int Version { get; set; } = 1;
    /// <summary>当前启用的显示器型号/配置 id（对应 profiles[].id）。</summary>
    public string ActiveProfile { get; set; } = "lg-32un880";
    public List<MonitorProfile> Profiles { get; set; } = new();
}

public sealed class MonitorProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<MonitorSource> Sources { get; set; } = new();
}

public sealed class MonitorSource
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Desc { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public MonitorAction Action { get; set; } = new();
}

/// <summary>
/// 点击输入源时执行的动作：
/// - type=m1ddc：通过 m1ddc 设置 DDC 输入源，默认参数 set input-alt &lt;value&gt;，或显式提供 args；
/// - type=command：直接执行 command + args（自定义脚本/工具）。
/// </summary>
public sealed class MonitorAction
{
    public string Type { get; set; } = "m1ddc";
    /// <summary>m1ddc 通道，默认 input-alt（LG 32UN880 实测可用）。</summary>
    public string Channel { get; set; } = "input-alt";
    /// <summary>m1ddc 通道值，如 144 / 145 / 208 / 209。</summary>
    public string Value { get; set; } = "";
    /// <summary>完整参数列表；提供时优先于 Channel/Value 自动拼接。</summary>
    public List<string> Args { get; set; }
    public string Command { get; set; } = "";
}

public static class MonitorConfigStore
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string ConfigDir()
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        if (!string.IsNullOrWhiteSpace(RuntimeConfigStore.FilePath))
            return Path.GetDirectoryName(RuntimeConfigStore.FilePath) ?? AppContext.BaseDirectory;
        return Path.Combine(AppContext.BaseDirectory, "config");
    }

    public static string FilePath => Path.Combine(ConfigDir(), "monitor-config.json");

    public static MonitorConfigFile DefaultConfig() => new()
    {
        Version = 1,
        ActiveProfile = "lg-32un880",
        Profiles = new()
        {
            new MonitorProfile
            {
                Id = "lg-32un880",
                Name = "LG 32UN880",
                Description = "LG UltraFine Ergo 32UN880（默认配置：m1ddc input-alt 通道）",
                Sources = new()
                {
                    new MonitorSource { Key = "hdmi1", Label = "HDMI1", Desc = "输入源 1", Enabled = true,
                        Action = new MonitorAction { Type = "m1ddc", Channel = "input-alt", Value = "144" } },
                    new MonitorSource { Key = "hdmi2", Label = "HDMI2", Desc = "输入源 2", Enabled = true,
                        Action = new MonitorAction { Type = "m1ddc", Channel = "input-alt", Value = "145" } },
                    new MonitorSource { Key = "dp", Label = "DP", Desc = "输入源 3", Enabled = true,
                        Action = new MonitorAction { Type = "m1ddc", Channel = "input-alt", Value = "208" } },
                    new MonitorSource { Key = "typec", Label = "Type-C", Desc = "输入源 4", Enabled = true,
                        Action = new MonitorAction { Type = "m1ddc", Channel = "input-alt", Value = "209" } },
                }
            }
        }
    };

    public static MonitorConfigFile Load()
    {
        lock (Sync)
        {
            try
            {
                var path = FilePath;
                if (!File.Exists(path))
                {
                    var def = DefaultConfig();
                    try { WriteFile(path, def); } catch { /* 读取仍返回默认 */ }
                    return def;
                }
                var cfg = JsonSerializer.Deserialize<MonitorConfigFile>(File.ReadAllText(path), JsonOpts);
                if (cfg == null || cfg.Profiles == null || cfg.Profiles.Count == 0) return DefaultConfig();
                Normalize(cfg);
                return cfg;
            }
            catch { return DefaultConfig(); }
        }
    }

    public static MonitorProfile GetActiveProfile(MonitorConfigFile cfg)
    {
        if (cfg == null) return DefaultConfig().Profiles[0];
        var id = (cfg.ActiveProfile ?? "").Trim();
        var p = cfg.Profiles.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        return p ?? cfg.Profiles.FirstOrDefault();
    }

    public static (bool ok, string error, MonitorConfigFile config) Save(MonitorConfigFile cfg)
    {
        var err = Validate(cfg);
        if (!string.IsNullOrEmpty(err)) return (false, err, cfg);
        lock (Sync)
        {
            try
            {
                Normalize(cfg);
                WriteFile(FilePath, cfg);
                return (true, "", cfg);
            }
            catch (Exception ex) { return (false, ex.Message, cfg); }
        }
    }

    public static void ResetToDefault()
    {
        lock (Sync)
        {
            try { WriteFile(FilePath, DefaultConfig()); } catch { }
        }
    }

    public static string Validate(MonitorConfigFile cfg)
    {
        if (cfg == null) return "配置为空";
        if (cfg.Profiles == null || cfg.Profiles.Count == 0) return "profiles 至少需要 1 个显示器配置";
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in cfg.Profiles)
        {
            if (p == null) return "profiles 中存在空配置";
            p.Id = (p.Id ?? "").Trim();
            p.Name = (p.Name ?? "").Trim();
            if (p.Id.Length == 0) return "每个显示器配置必须有 id";
            if (!ids.Add(p.Id)) return $"显示器配置 id 重复：{p.Id}";
            if (p.Sources == null || p.Sources.Count == 0) return $"配置 {p.Id} 至少需要 1 个输入源";
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in p.Sources)
            {
                if (s == null) return $"配置 {p.Id} 中存在空输入源";
                s.Key = (s.Key ?? "").Trim();
                s.Label = (s.Label ?? "").Trim();
                if (s.Key.Length == 0) return $"配置 {p.Id} 的输入源必须有 key";
                if (!keys.Add(s.Key)) return $"配置 {p.Id} 的输入源 key 重复：{s.Key}";
                if (s.Label.Length == 0) s.Label = s.Key;
                var a = s.Action ??= new MonitorAction();
                a.Type = (a.Type ?? "m1ddc").Trim().ToLowerInvariant();
                if (a.Type != "m1ddc" && a.Type != "command") return $"配置 {p.Id} 的输入源 {s.Key} action.type 只支持 m1ddc / command";
                if (a.Type == "m1ddc")
                {
                    var hasArgs = a.Args != null && a.Args.Count > 0;
                    if (!hasArgs && string.IsNullOrWhiteSpace(a.Value))
                        return $"配置 {p.Id} 的输入源 {s.Key} 使用 m1ddc 时需要提供 action.value 或 action.args";
                }
                else if (a.Type == "command" && string.IsNullOrWhiteSpace(a.Command))
                {
                    return $"配置 {p.Id} 的输入源 {s.Key} 使用 command 时需要提供 action.command";
                }
            }
        }
        var active = (cfg.ActiveProfile ?? "").Trim();
        if (active.Length == 0 || !ids.Contains(active))
        {
            // 默认选中第一个 profile
            cfg.ActiveProfile = cfg.Profiles[0].Id;
        }
        return "";
    }

    private static void Normalize(MonitorConfigFile cfg)
    {
        cfg.Profiles ??= new();
        cfg.ActiveProfile = (cfg.ActiveProfile ?? "").Trim();
        foreach (var p in cfg.Profiles)
        {
            p.Id = (p.Id ?? "").Trim();
            p.Name = string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name.Trim();
            p.Sources ??= new();
            foreach (var s in p.Sources)
            {
                s.Key = (s.Key ?? "").Trim();
                s.Label = string.IsNullOrWhiteSpace(s.Label) ? s.Key : s.Label.Trim();
                s.Action ??= new MonitorAction();
                s.Action.Type = string.IsNullOrWhiteSpace(s.Action.Type) ? "m1ddc" : s.Action.Type.Trim().ToLowerInvariant();
                if (s.Action.Args != null) s.Action.Args = s.Action.Args.Where(x => x != null).ToList();
            }
        }
        if (string.IsNullOrWhiteSpace(cfg.ActiveProfile) || !cfg.Profiles.Any(p => string.Equals(p.Id, cfg.ActiveProfile, StringComparison.OrdinalIgnoreCase)))
            cfg.ActiveProfile = cfg.Profiles.FirstOrDefault()?.Id ?? "";
    }

    private static void WriteFile(string path, MonitorConfigFile cfg)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOpts));
        File.Move(tmp, path, true);
    }
}
