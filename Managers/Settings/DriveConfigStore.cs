using System.Text.Json;

namespace Managers.Settings;

/// <summary>
/// 驱动器/文件夹统一配置的持久化层。这是「不选文件夹的扫描」的唯一运行时可改来源。
/// 持久化到二进制旁的 drives-config.json；由它派生：
///   - ManagementSetting.ManagedDrives（挂载路径，供 /api/browse、/api/drives、GetDestRoot）
///   - AvPlayerSetting.VideoDirectories（每个 drive × folder 的 {MountPath}/{folder} 全路径）
///   - GetScanFolders()（本地文件扫描用的同一份全路径）
/// </summary>
public static class DriveConfigStore
{
    private static string ConfigPath
    {
        get
        {
            var envDir = Environment.GetEnvironmentVariable("HOMEAV_CONFIG_DIR");
            var baseDir = string.IsNullOrWhiteSpace(envDir) ? AppContext.BaseDirectory : envDir;
            return Path.Combine(baseDir, "drives-config.json");
        }
    }
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static List<ManagedDrive> Drives { get; private set; } = new();

    /// <summary>
    /// 加载驱动器配置到静态字段。优先级：drives-config.json > 播种（从 ManagementSetting.ManagedDrives，
    /// Windows 下为空则回退 GetLogicalDrives）。随后 Apply() 派生其它静态字段。
    /// </summary>
    public static void Load()
    {
        if (File.Exists(ConfigPath))
        {
            try
            {
                var json = File.ReadAllText(ConfigPath);
                var drives = JsonSerializer.Deserialize<List<ManagedDrive>>(json, JsonOptions);
                if (drives != null && drives.Count > 0)
                {
                    Drives = drives;
                    Apply();
                    return;
                }
            }
            catch
            {
                // 配置损坏就忽略，走播种逻辑
            }
        }

        Seed();
        Persist(); // 首次播种时把配置落盘，让 drives-config.json 立即生成供用户编辑
        Apply();
    }

    private static void Seed()
    {
        var mounts = new List<string>();
        if (ManagementSetting.ManagedDrives != null && ManagementSetting.ManagedDrives.Count > 0)
        {
            mounts = ManagementSetting.ManagedDrives;
        }
        else if (OperatingSystem.IsWindows())
        {
            mounts = Environment.GetLogicalDrives().ToList();
        }

        Drives = mounts.Select(LetterFromMount).ToList();
    }

    /// <summary>从挂载路径推导盘符：/Users/.../mnt/G → "G"，Windows "C:\" → "C"。
    /// 盘内文件夹播种自该挂载路径下真实存在的子目录名，而不是硬编码 fin/keep。</summary>
    private static ManagedDrive LetterFromMount(string mountPath)
    {
        var trimmed = mountPath
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .TrimEnd(':');
        var name = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(name))
        {
            name = trimmed;
        }

        return new ManagedDrive
        {
            Letter = name,
            MountPath = mountPath,
            Folders = GetSubfolderNames(mountPath),
        };
    }

    /// <summary>列出挂载路径下真实存在的顶层子目录名（仅名字，非完整路径）。目录不存在或无权访问时返回空列表。</summary>
    private static List<string> GetSubfolderNames(string mountPath)
    {
        var result = new List<string>();
        try
        {
            if (Directory.Exists(mountPath))
            {
                foreach (var dir in Directory.GetDirectories(mountPath))
                {
                    result.Add(Path.GetFileName(dir));
                }
                result.Sort(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // 无权限 / IO 异常：返回空，避免启动失败
        }
        return result;
    }

    /// <summary>写一份新的驱动器配置到 drives-config.json + 同步派生字段。调用方负责触发重扫。</summary>
    public static void Save(List<ManagedDrive> drives)
    {
        Drives = drives ?? new List<ManagedDrive>();
        Persist();
        Apply();
    }

    private static void Persist()
    {
        var json = JsonSerializer.Serialize(Drives, JsonOptions);
        File.WriteAllText(ConfigPath, json);
    }

    private static void Apply()
    {
        ManagementSetting.ManagedDrives = Drives.Select(d => d.MountPath).ToList();
        AvPlayerSetting.VideoDirectories = Drives
            .SelectMany(d => d.Folders.Select(f => new AvPlayerDirectory
            {
                Path = Path.Combine(d.MountPath, f),
                Label = $"{d.Letter}/{f}",
            }))
            .ToList();
    }

    /// <summary>所有 drive × folder 的全路径列表，供本地文件扫描（播放 tab / 全局去重）使用。</summary>
    public static List<string> GetScanFolders() =>
        Drives.SelectMany(d => d.Folders.Select(f => Path.Combine(d.MountPath, f))).ToList();

    /// <summary>drives-config.json 的完整路径（仅用于前端显示/调试）。</summary>
    public static string ConfigFilePath => ConfigPath;

    /// <summary>
    /// 判断一个完整路径是否位于任一受管盘（<see cref="ManagementSetting.ManagedDrives"/>）之下。
    /// 用于 API 破坏性端点（删除/移动）的路径白名单：防止 LAN 上任意调用者直接把服务器任意路径
    /// POST 给 /api/*，绕过 UI 直接 File.Delete 服务器上的任何文件。
    /// <para>边界规则：路径等于受管盘根，或以 受管盘根 + 目录分隔符 开头（G:\ 不匹配 G:\Keep2）。
    /// 受管盘为空（drives-config 缺失）时返回 true——没有边界可界定，保持旧行为；鉴权靠 AuthToken 中间件。</para>
    /// </summary>
    public static bool IsPathUnderManagedDrives(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            return false;
        }

        var roots = ManagementSetting.ManagedDrives;
        if (roots == null || roots.Count == 0)
        {
            // 未配置受管盘时无法界定边界：放行保持兼容（真正的防护交给条件鉴权中间件）。
            return true;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;

            string rootFull;
            try
            {
                rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                continue;
            }

            if (full.Length < rootFull.Length || !full.StartsWith(rootFull, comparison))
            {
                continue;
            }

            // 相同长度 = 路径就是盘根本身；否则下一个字符必须是分隔符（G:\Keep 不等于 G:\Keep2）
            if (full.Length == rootFull.Length)
            {
                return true;
            }
            var next = full[rootFull.Length];
            if (next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar)
            {
                return true;
            }
        }

        return false;
    }
}
