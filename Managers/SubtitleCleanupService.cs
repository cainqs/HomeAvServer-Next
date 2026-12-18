using Managers.Helper;

namespace Managers;

/// <summary>
/// 去无字幕文件清理：同目录存在 XXX-C.* 字幕版时，把同目录普通版 XXX.* 移入回收站；
/// 删除普通版前如缺少 XXX-C.jpg 而同目录有 XXX.jpg，先复制封面；然后普通版的 XXX.jpg 也移入回收站。
/// </summary>
public static class SubtitleCleanupService
{
    public sealed class CleanupGroup
    {
        public string Code { get; set; } = "";
        public string Dir { get; set; } = "";
        public string BaseStem { get; set; } = "";
        public string SubtitleFile { get; set; } = "";
        public List<string> NormalFiles { get; set; } = new();
        public bool BaseCoverExists { get; set; }
        public bool SubtitleCoverExists { get; set; }
    }

    public sealed class CleanResult
    {
        public int DeletedFiles { get; set; }
        public int CopiedCovers { get; set; }
        public int TrashedCovers { get; set; }
        public int Skipped { get; set; }
        public int Failed { get; set; }
    }

    private static bool IsVideo(string path)
    {
        var ext = Path.GetExtension(path).TrimStart('.');
        return ext.Length > 0 && Utility.VideoExtensionSet.Contains(ext);
    }

    private static bool IsSubtitleStem(string stem) =>
        !string.IsNullOrEmpty(stem) && stem.EndsWith("-C", StringComparison.OrdinalIgnoreCase);

    public static List<CleanupGroup> Scan(string root)
    {
        var groups = new List<CleanupGroup>();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return groups;

        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (!IsVideo(f)) continue;
                var d = Path.GetDirectoryName(f);
                if (string.IsNullOrWhiteSpace(d)) continue;
                // 跳过应用回收站目录
                if (Path.GetFileName(d).Equals(TrashHelper.TrashFolderName, StringComparison.OrdinalIgnoreCase)) continue;
                dirs.Add(d);
            }
        }
        catch { /* 遇到无权访问目录时保留已扫描结果 */ }

        foreach (var dir in dirs)
        {
            string[] files;
            try { files = Directory.GetFiles(dir); } catch { continue; }
            var byStem = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                if (!IsVideo(f)) continue;
                var stem = Path.GetFileNameWithoutExtension(f);
                if (!byStem.TryGetValue(stem, out var list)) byStem[stem] = list = new List<string>();
                list.Add(f);
            }

            foreach (var kv in byStem)
            {
                var stem = kv.Key;
                if (IsSubtitleStem(stem)) continue;
                var subStem = stem + "-C";
                if (!byStem.TryGetValue(subStem, out var subFiles) || subFiles.Count == 0) continue;
                var sub = subFiles.FirstOrDefault(f =>
                {
                    try { return File.Exists(f) && new FileInfo(f).Length > 0; } catch { return false; }
                });
                if (sub == null) continue;

                var baseCover = Path.Combine(dir, stem + ".jpg");
                var subCover = Path.Combine(dir, subStem + ".jpg");
                groups.Add(new CleanupGroup
                {
                    Code = Utility.AvCodeRegex.Match(stem).Value.ToUpperInvariant(),
                    Dir = dir,
                    BaseStem = stem,
                    SubtitleFile = sub,
                    NormalFiles = kv.Value.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                    BaseCoverExists = File.Exists(baseCover),
                    SubtitleCoverExists = File.Exists(subCover)
                });
            }
        }
        return groups.OrderBy(g => g.Dir, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.BaseStem, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static CleanResult Clean(IEnumerable<CleanupGroup> groups, Action<string> log = null)
    {
        var result = new CleanResult();
        foreach (var g in groups ?? Enumerable.Empty<CleanupGroup>())
        {
            try
            {
                var dir = (g.Dir ?? "").Trim();
                var baseStem = (g.BaseStem ?? "").Trim();
                if (dir.Length == 0 || baseStem.Length == 0 || IsSubtitleStem(baseStem)) { result.Skipped++; continue; }

                // 从磁盘重新核验 -C 字幕版有效性，不信任客户端传来状态
                var subStem = baseStem + "-C";
                string subFile = null;
                foreach (var f in Directory.GetFiles(dir))
                {
                    if (!IsVideo(f)) continue;
                    if (!Path.GetFileNameWithoutExtension(f).Equals(subStem, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var fi = new FileInfo(f);
                        if (fi.Exists && fi.Length > 0) { subFile = f; break; }
                    }
                    catch { }
                }
                if (subFile == null)
                {
                    log?.Invoke($"⚠️ 跳过（找不到有效的 -C 字幕版）：{baseStem}");
                    result.Skipped++;
                    continue;
                }

                // 1) 封面：XXX.jpg → XXX-C.jpg（仅当 -C 封面不存在）
                var baseCover = Path.Combine(dir, baseStem + ".jpg");
                var subCover = Path.Combine(dir, subStem + ".jpg");
                if (!File.Exists(subCover) && File.Exists(baseCover))
                {
                    try
                    {
                        File.Copy(baseCover, subCover);
                        result.CopiedCovers++;
                        log?.Invoke($"🖼 复制封面：{Path.GetFileName(baseCover)} → {Path.GetFileName(subCover)}");
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"⚠️ 复制封面失败（{Path.GetFileName(baseCover)}）：{ex.Message}");
                    }
                }
                else if (!File.Exists(baseCover) && !File.Exists(subCover))
                {
                    log?.Invoke($"ℹ️ 无同名封面可复制：{baseStem}（可稍后补封面）");
                }

                // 2) 删除普通版视频（只处理同目录同 stem 的真实普通版文件）
                var normals = (g.NormalFiles ?? new List<string>())
                    .Where(f => !string.IsNullOrWhiteSpace(f))
                    .Select(Path.GetFullPath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                foreach (var nf in normals)
                {
                    if (!File.Exists(nf)) { result.Skipped++; continue; }
                    var ndir = Path.GetDirectoryName(nf) ?? "";
                    var nstem = Path.GetFileNameWithoutExtension(nf);
                    if (!string.Equals(Path.GetFullPath(ndir), Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(nstem, baseStem, StringComparison.OrdinalIgnoreCase)
                        || !IsVideo(nf))
                    {
                        log?.Invoke($"⚠️ 跳过不合法普通版路径：{nf}");
                        result.Skipped++;
                        continue;
                    }
                    try
                    {
                        var moved = TrashHelper.MoveToTrash(nf);
                        if (moved != null)
                        {
                            result.DeletedFiles++;
                            log?.Invoke($"🗑 普通版 → .trash：{Path.GetFileName(nf)}");
                        }
                    }
                    catch (Exception ex)
                    {
                        result.Failed++;
                        log?.Invoke($"❌ 移入回收站失败 {nf}：{ex.Message}");
                    }
                }

                // 3) 普通版封面变多余：移入回收站（已先复制到 -C 封面）
                if (File.Exists(baseCover))
                {
                    try
                    {
                        var moved = TrashHelper.MoveToTrash(baseCover);
                        if (moved != null)
                        {
                            result.TrashedCovers++;
                            log?.Invoke($"🗑 多余封面 → .trash：{Path.GetFileName(baseCover)}");
                        }
                    }
                    catch (Exception ex)
                    {
                        result.Failed++;
                        log?.Invoke($"❌ 多余封面移入回收站失败 {baseCover}：{ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                result.Failed++;
                log?.Invoke($"❌ 处理失败 {g.Dir}/{g.BaseStem}：{ex.Message}");
            }
        }
        return result;
    }
}
