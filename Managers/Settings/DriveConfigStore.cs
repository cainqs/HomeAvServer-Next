using System.Text.Json;
using JavLibraryCrawler;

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

    private static string ConventionalFoldersPath
    {
        get
        {
            var envDir = Environment.GetEnvironmentVariable("HOMEAV_CONFIG_DIR");
            var baseDir = string.IsNullOrWhiteSpace(envDir) ? AppContext.BaseDirectory : envDir;
            return Path.Combine(baseDir, "conventional-folders.json");
        }
    }

    private static List<string>? _conventionalFolders;

    /// <summary>默认约定文件夹（首次/配置文件不存在时）：来自 Folders:Names + Download。</summary>
    public static List<string> DefaultConventionalFolders()
    {
        var names = new[]
        {
            FolderSetting.Keep, FolderSetting.Fin, FolderSetting.RenamedFolder, FolderSetting.RemoveFolder,
            FolderSetting.NeedToMerge, FolderSetting.OkToUpload, FolderSetting.NotFound, FolderSetting.Temp,
            FolderSetting.VR, FolderSetting.US, FolderSetting.Uncensored, "Download"
        };
        return names
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 每个驱动器默认读取的全部约定俗成文件夹（可在配置页增删，持久化到 conventional-folders.json）。
    /// 配置页不需要校验这些子文件夹是否存在——不存在的目录扫描时自然跳过。
    /// </summary>
    public static List<string> ConventionalFolders()
    {
        if (_conventionalFolders != null) return new List<string>(_conventionalFolders);
        try
        {
            if (File.Exists(ConventionalFoldersPath))
            {
                var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(ConventionalFoldersPath), JsonOptions);
                if (list != null)
                {
                    _conventionalFolders = CleanFolderNames(list);
                    return new List<string>(_conventionalFolders);
                }
            }
        }
        catch { /* 损坏则回退默认 */ }
        _conventionalFolders = DefaultConventionalFolders();
        return new List<string>(_conventionalFolders);
    }

    private static List<string> CleanFolderNames(IEnumerable<string> folders)
    {
        return (folders ?? Enumerable.Empty<string>())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Where(n => !n.Contains('/') && !n.Contains('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>保存约定文件夹列表（立即生效并刷新各驱动器 folders / 派生扫描目录）。</summary>
    public static List<string> SaveConventionalFolders(IEnumerable<string> folders)
    {
        _conventionalFolders = CleanFolderNames(folders);
        try
        {
            var dir = Path.GetDirectoryName(ConventionalFoldersPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(ConventionalFoldersPath, JsonSerializer.Serialize(_conventionalFolders, JsonOptions));
        }
        catch { /* 写盘失败不影响内存生效 */ }
        NormalizeDrives();
        try { Persist(); } catch { }
        Apply();
        return new List<string>(_conventionalFolders);
    }

    private static string DeriveLetter(string mountPath)
    {
        var trimmed = (mountPath ?? "").Trim()
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .TrimEnd(':');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    /// <summary>规整驱动器列表：去空路径/去重，盘符缺失时从路径推导，folders 统一设为全部约定俗成文件夹。</summary>
    private static void NormalizeDrives()
    {
        var normalized = new List<ManagedDrive>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var d in Drives ?? new List<ManagedDrive>())
        {
            if (d == null) continue;
            var mountPath = (d.MountPath ?? "").Trim();
            if (string.IsNullOrWhiteSpace(mountPath)) continue;
            if (!seen.Add(mountPath)) continue;
            var letter = (d.Letter ?? "").Trim();
            if (string.IsNullOrWhiteSpace(letter)) letter = DeriveLetter(mountPath);
            normalized.Add(new ManagedDrive
            {
                Letter = letter,
                MountPath = mountPath,
                Folders = ConventionalFolders()
            });
        }
        Drives = normalized;
    }

    /// <summary>
    /// 加载驱动器配置到静态字段。优先级：drives-config.json > 播种（从 ManagementSetting.ManagedDrives，
    /// Windows 下为空则回退 GetLogicalDrives）。随后 Apply() 派生其它静态字段。
    /// </summary>
    public static void Load()
    {
        // 重新读取 conventional-folders.json（配置恢复后调用本方法即可立即生效，不再沿用旧内存缓存）
        _conventionalFolders = null;
        if (File.Exists(ConfigPath))
        {
            try
            {
                var json = File.ReadAllText(ConfigPath);
                var drives = JsonSerializer.Deserialize<List<ManagedDrive>>(json, JsonOptions);
                if (drives != null && drives.Count > 0)
                {
                    Drives = drives;
                    NormalizeDrives();
                    try { Persist(); } catch { /* 只读部署目录时忽略规范化写回 */ }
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

    /// <summary>
    /// 客户端本机文件服务专用加载：只读取本机 client-config/drives-config.json，
    /// 不存在/为空时保持空列表（绝不自动播种 Windows 所有盘符，也不与服务器共享配置）。
    /// </summary>
    public static void LoadClient()
    {
        // 同 Load()：清掉约定文件夹缓存，使恢复后的 conventional-folders.json 立即生效
        _conventionalFolders = null;
        if (File.Exists(ConfigPath))
        {
            try
            {
                var json = File.ReadAllText(ConfigPath);
                var drives = JsonSerializer.Deserialize<List<ManagedDrive>>(json, JsonOptions);
                if (drives != null)
                {
                    Drives = drives;
                    NormalizeDrives();
                    try { Persist(); } catch { /* 忽略规范化写回失败 */ }
                    Apply();
                    ManagementSetting.MountRoot = null;
                    return;
                }
            }
            catch
            {
                // 配置损坏则回退空列表
            }
        }

        Drives = new List<ManagedDrive>();
        NormalizeDrives();
        try { Persist(); } catch { }
        Apply();
        ManagementSetting.MountRoot = null;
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

        Drives = mounts.Select(m => new ManagedDrive
        {
            Letter = DeriveLetter(m),
            MountPath = m,
            Folders = ConventionalFolders(),
        }).ToList();
        NormalizeDrives();
    }

    /// <summary>写一份新的驱动器配置到 drives-config.json + 同步派生字段。调用方负责触发重扫。</summary>
    public static void Save(List<ManagedDrive> drives)
    {
        Drives = drives ?? new List<ManagedDrive>();
        NormalizeDrives();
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
        NormalizeDrives();
        var folders = ConventionalFolders();
        ManagementSetting.ManagedDrives = Drives.Select(d => d.MountPath).ToList();
        AvPlayerSetting.VideoDirectories = Drives
            .SelectMany(d => folders.Select(f => new AvPlayerDirectory
            {
                Path = Path.Combine(d.MountPath, f),
                Label = $"{d.Letter}/{f}",
            }))
            .ToList();
        CrawlerSetting.LocalScanFolders = Drives
            .SelectMany(d => folders.Select(f => Path.Combine(d.MountPath, f)))
            .ToList();
    }

    /// <summary>所有 drive × 约定俗成 folder 的全路径列表，供本地文件扫描（播放 tab / 全局去重）使用。</summary>
    public static List<string> GetScanFolders()
    {
        var folders = ConventionalFolders();
        return Drives.SelectMany(d => folders.Select(f => Path.Combine(d.MountPath, f))).ToList();
    }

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
