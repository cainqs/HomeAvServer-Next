using System.Text.RegularExpressions;
using JavLibraryCrawler.Services;
using Managers.Helper;
using Managers.Settings;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 115 云下载本地状态：
///  - 读取 115 网盘根目录「云下载」文件夹的顶层内容（即 115 客户端「云下载」中展示的文件或文件夹）；
///    列表内存缓存 5 分钟，refresh 强制重取；
///  - 枚举本地 115 下载目录（如 P:\Download\115，服务端经 SMB 挂载）的顶层条目（文件或文件夹，跳过 .115chrome 附属文件）；
///  - 按名称（忽略大小写 / 去站点前缀 / 去扩展名 / 去重复后缀 (1)）与番号提取做匹配，标注每个云下载条目是否本地已有；
///  - 支持删除本地已存在且与所选条目匹配的顶层条目（文件删除时一并删 .115chrome_* 附属文件；文件夹递归删除）。
/// 本地目录每次实时枚举，删除后立即反映；状态由服务端统一计算，server 网页与 client 桌面端看到一致结果。
/// </summary>
public static class D115CloudLocalService
{
    /// <summary>可选：用分号分隔的额外/覆盖本地云下载目录（默认自动发现各驱动器的 Download/115）。</summary>
    public const string CloudDirsEnv = "HOMEAV_D115_CLOUD_DIRS";
    private static readonly TimeSpan ItemsTtl = TimeSpan.FromMinutes(5);
    private static readonly SemaphoreSlim Sync = new(1, 1);
    private static List<D115Service.D115CloudFolderItem> _cachedItems = new();
    private static DateTime _cachedAtUtc = DateTime.MinValue;
    private static string _cachedWarning = "";

    private static readonly Regex SidecarRegex = new(@"\.115chrome_\d+(_\d+)?(\.cfg)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CopySuffixRegex = new(@"\s*\(\d+\)$", RegexOptions.Compiled);
    private static readonly Regex SitePrefixRegex = new(@"^[^@/\\]{1,80}@", RegexOptions.Compiled);

    public sealed class LocalEntryInfo
    {
        public string name { get; set; } = "";
        public string path { get; set; } = "";
        public bool isDir { get; set; }
        public long size { get; set; }
    }

    public sealed class CloudLocalItem
    {
        public string key { get; set; } = "";
        public string name { get; set; } = "";
        public bool isDir { get; set; }              // 115 云下载文件夹里的条目类型（文件/文件夹）
        public long size { get; set; }
        public string sizeText { get; set; } = "";
        public string timeText { get; set; } = "";
        public string code { get; set; } = "";
        public bool localExists { get; set; }
        public List<LocalEntryInfo> localEntries { get; set; } = new();
    }

    public sealed class StatusResult
    {
        public bool ok { get; set; } = true;
        public string? msg { get; set; }
        public string? warning { get; set; }
        /// <summary>Windows 媒体主机离线（已启用远程电源在线检测）时为 true：无法读取本地挂载目录。</summary>
        public bool hostOffline { get; set; }
        public string? hostName { get; set; }
        public bool wakeConfigured { get; set; }
        public long scannedAt { get; set; }
        public List<string> localDirs { get; set; } = new();
        public int totalItems { get; set; }
        public int localMatched { get; set; }
        public int localEntryCount { get; set; }
        public List<CloudLocalItem> items { get; set; } = new();
    }

    public sealed class DeleteResult
    {
        public bool ok { get; set; } = true;
        public string? msg { get; set; }
        public bool dryRun { get; set; }
        public List<string> deleted { get; set; } = new();
        public List<DeleteFail> failed { get; set; } = new();
    }

    public sealed class DeleteFail
    {
        public string path { get; set; } = "";
        public string error { get; set; } = "";
    }

    public static List<string> DiscoverLocalDirs()
    {
        var dirs = new List<string>();
        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                var full = Path.GetFullPath(p.Trim());
                if (Directory.Exists(full) && !dirs.Any(d => string.Equals(d, full, StringComparison.OrdinalIgnoreCase)))
                    dirs.Add(full);
            }
            catch { /* ignore invalid */ }
        }

        var env = Environment.GetEnvironmentVariable(CloudDirsEnv);
        if (!string.IsNullOrWhiteSpace(env))
        {
            foreach (var part in env.Split(new[] { ';', '\n' }, StringSplitOptions.RemoveEmptyEntries)) Add(part);
        }
        foreach (var drive in DriveConfigStore.Drives)
        {
            if (string.IsNullOrWhiteSpace(drive.MountPath)) continue;
            Add(Path.Combine(drive.MountPath, "Download", "115"));
        }
        return dirs;
    }

    private static List<LocalEntryInfo> ListLocalEntries(List<string> dirs)
    {
        var list = new List<LocalEntryInfo>();
        foreach (var dir in dirs)
        {
            string[] fulls;
            try { fulls = Directory.GetFileSystemEntries(dir); }
            catch { continue; }
            foreach (var full in fulls)
            {
                var name = Path.GetFileName(full);
                if (string.IsNullOrEmpty(name)) continue;
                if (name.StartsWith(".")) continue;                       // .DS_Store 等
                if (SidecarRegex.IsMatch(name)) continue;                  // 115 下载附属文件不单独成条
                bool isDir;
                long size = 0;
                try
                {
                    if (Directory.Exists(full)) isDir = true;
                    else { isDir = false; size = new FileInfo(full).Length; }
                }
                catch { continue; }
                list.Add(new LocalEntryInfo { name = name, path = full, isDir = isDir, size = size });
            }
        }
        return list;
    }

    private static string NormTrim(string s) => (s ?? "").Trim().TrimEnd('.', ' ');

    private static IEnumerable<string> NormKeys(LocalEntryInfo e)
    {
        var raw = NormTrim(e.name);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void add(string s)
        {
            s = NormTrim(s);
            if (s.Length > 0) set.Add(s);
        }
        add(raw);
        var noCopy = CopySuffixRegex.Replace(raw, "");
        add(noCopy);
        var stem = e.isDir ? noCopy : Path.GetFileNameWithoutExtension(noCopy);
        add(stem);
        add(SitePrefixRegex.Replace(stem, ""));
        add(SitePrefixRegex.Replace(noCopy, ""));
        return set;
    }

    private sealed class LocalMatcher
    {
        private readonly Dictionary<string, List<LocalEntryInfo>> _byNorm = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<LocalEntryInfo>> _byCode = new(StringComparer.OrdinalIgnoreCase);

        public LocalMatcher(IEnumerable<LocalEntryInfo> entries)
        {
            foreach (var e in entries)
            {
                foreach (var k in NormKeys(e)) Add(_byNorm, k, e);
                var code = AvFileCode.ExtractCode(e.name);
                if (!string.IsNullOrEmpty(code)) Add(_byCode, code, e);
            }
        }

        private static void Add(Dictionary<string, List<LocalEntryInfo>> map, string key, LocalEntryInfo e)
        {
            if (!map.TryGetValue(key, out var l)) map[key] = l = new List<LocalEntryInfo>();
            if (!l.Contains(e)) l.Add(e);
        }

        public List<LocalEntryInfo> Match(string taskName)
        {
            var res = new List<LocalEntryInfo>();
            var raw = NormTrim(taskName);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void addKey(string k)
            {
                k = NormTrim(k);
                if (k.Length > 0) keys.Add(k);
            }
            addKey(raw);
            var noCopy = CopySuffixRegex.Replace(raw, "");
            addKey(noCopy);
            addKey(SitePrefixRegex.Replace(noCopy, ""));
            addKey(Path.GetFileNameWithoutExtension(noCopy));
            addKey(Path.GetFileNameWithoutExtension(SitePrefixRegex.Replace(noCopy, "")));
            foreach (var k in keys)
                if (_byNorm.TryGetValue(k, out var l))
                    foreach (var e in l) if (!res.Contains(e)) res.Add(e);

            // 名称没命中时按番号兜底（例如本地文件名带站点前缀 4k688.com@DSOD-159.mp4 ↔ 云下载条目 DSOD-159）
            if (res.Count == 0)
            {
                var code = AvFileCode.ExtractCode(raw);
                if (!string.IsNullOrEmpty(code) && code.Length >= 5 && _byCode.TryGetValue(code, out var lc))
                    foreach (var e in lc) if (!res.Contains(e)) res.Add(e);
            }
            return res;
        }
    }

    public static async Task<StatusResult> GetStatusAsync(bool refresh, CancellationToken ct = default)
    {
        // Windows 媒体主机离线（已启用远程电源在线检测）时，本地 115 下载目录在 SMB 挂载上不可读：
        // 立即返回清晰状态而不是等待目录枚举超时（DiscoverLocalDirs/ListLocalEntries 会卡在 SMB 访问）。
        var offline = await PowerControlService.GetOfflineHostStatusAsync(ct);
        if (offline != null)
        {
            return new StatusResult
            {
                ok = false,
                hostOffline = true,
                hostName = offline.Name,
                wakeConfigured = offline.WakeConfigured,
                msg = $"{PowerControlService.DescribeOffline(offline)}，无法读取本地云下载目录；请先唤醒主机后再刷新。",
                scannedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
        }

        string? warning = null;
        await Sync.WaitAsync(ct);
        try
        {
            var now = DateTime.UtcNow;
            if (refresh || _cachedItems.Count == 0 || now - _cachedAtUtc > ItemsTtl)
            {
                try
                {
                    var fresh = await new D115Service().ListCloudDownloadFolderAsync(ct);
                    _cachedItems = fresh;
                    _cachedAtUtc = now;
                    _cachedWarning = "";
                }
                catch (Exception ex) when (_cachedItems.Count > 0)
                {
                    warning = $"刷新 115 云下载文件夹失败，显示上次缓存：{ex.Message}";
                    _cachedWarning = warning;
                }
                catch (Exception ex)
                {
                    return new StatusResult { ok = false, msg = $"读取 115 云下载文件夹失败：{ex.Message}" };
                }
            }
            else if (!string.IsNullOrEmpty(_cachedWarning))
            {
                warning = _cachedWarning;
            }
        }
        finally { Sync.Release(); }

        List<D115Service.D115CloudFolderItem> cloudItems;
        await Sync.WaitAsync(ct);
        try { cloudItems = _cachedItems.ToList(); }
        finally { Sync.Release(); }

        var dirs = DiscoverLocalDirs();
        var entries = ListLocalEntries(dirs);
        var matcher = new LocalMatcher(entries);
        var items = new List<CloudLocalItem>(cloudItems.Count);
        foreach (var t in cloudItems)
        {
            var matched = matcher.Match(t.Name);
            items.Add(new CloudLocalItem
            {
                key = t.Id,
                name = t.Name,
                isDir = t.IsDir,
                size = t.Size,
                sizeText = FormatBytes(t.Size),
                timeText = FormatUnixTime(t.Time),
                code = AvFileCode.ExtractCode(t.Name),
                localExists = matched.Count > 0,
                localEntries = matched.Select(e => new LocalEntryInfo { name = e.name, path = e.path, isDir = e.isDir, size = e.size }).ToList()
            });
        }

        return new StatusResult
        {
            ok = true,
            warning = warning,
            scannedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            localDirs = dirs,
            totalItems = cloudItems.Count,
            localMatched = items.Count(i => i.localExists),
            localEntryCount = entries.Count,
            items = items
        };
    }

    public static async Task<DeleteResult> DeleteAsync(List<string>? keys, bool dryRun, CancellationToken ct = default)
    {
        var result = new DeleteResult { dryRun = dryRun };
        var keySet = new HashSet<string>((keys ?? new List<string>()).Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.Ordinal);
        if (keySet.Count == 0) { result.ok = false; result.msg = "未选择要删除的条目"; return result; }

        var status = await GetStatusAsync(false, ct);
        if (!status.ok) { result.ok = false; result.msg = status.msg; return result; }

        var dirs = status.localDirs
            .Select(d => { try { return Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); } catch { return ""; } })
            .Where(d => d.Length > 0)
            .ToList();

        var targets = new List<LocalEntryInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in status.items)
        {
            if (!keySet.Contains(item.key) || !item.localExists) continue;
            foreach (var e in item.localEntries)
            {
                string full;
                try { full = Path.GetFullPath(e.path); } catch { continue; }
                var parent = Path.GetDirectoryName(full) ?? "";
                // 只允许删除本地云下载目录的顶层条目（文件或文件夹），不信任客户端传来的任何路径
                var inCloudDir = dirs.Any(d => string.Equals(d, parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));
                if (!inCloudDir)
                {
                    result.failed.Add(new DeleteFail { path = e.path, error = "不在本地云下载目录顶层，已跳过" });
                    continue;
                }
                if (seen.Add(full)) targets.Add(new LocalEntryInfo { name = e.name, path = full, isDir = e.isDir, size = e.size });
            }
        }
        if (targets.Count == 0) { result.ok = false; result.msg = "所选条目没有可删除的本地文件/文件夹"; return result; }

        foreach (var t in targets)
        {
            if (dryRun) { result.deleted.Add(t.path); continue; }
            try
            {
                if (Directory.Exists(t.path))
                {
                    Directory.Delete(t.path, recursive: true);
                }
                else if (File.Exists(t.path))
                {
                    File.Delete(t.path);
                }
                else
                {
                    result.failed.Add(new DeleteFail { path = t.path, error = "文件/文件夹不存在" });
                    continue;
                }
                DeleteSidecars(t.path, t.name);
                result.deleted.Add(t.path);
            }
            catch (Exception ex)
            {
                result.failed.Add(new DeleteFail { path = t.path, error = ex.Message });
            }
        }
        result.ok = result.failed.Count == 0;
        if (!result.ok) result.msg = $"{result.failed.Count} 项删除失败";
        return result;
    }

    private static void DeleteSidecars(string fullPath, string entryName)
    {
        try
        {
            var parent = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
            var prefix = entryName + ".115chrome_";
            foreach (var f in Directory.GetFiles(parent))
            {
                var n = Path.GetFileName(f);
                if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(f); } catch { /* 附属文件删除失败不影响主条目 */ }
                }
            }
        }
        catch { /* ignore */ }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "";
        double gb = 1024.0 * 1024 * 1024;
        if (bytes >= gb) return (bytes / gb).ToString("0.00") + " GB";
        double mb = 1024.0 * 1024;
        if (bytes >= mb) return (bytes / mb).ToString("0.0") + " MB";
        double kb = 1024.0;
        if (bytes >= kb) return (bytes / kb).ToString("0") + " KB";
        return bytes + " B";
    }

    private static string FormatUnixTime(long unix)
    {
        if (unix <= 0) return "";
        try { return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"); }
        catch { return ""; }
    }
}
