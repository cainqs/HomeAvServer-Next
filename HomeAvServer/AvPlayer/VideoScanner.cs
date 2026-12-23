using Managers.Helper;
using Managers.Settings;
using System.Text.Json;

namespace HomeAvServer.AvPlayer;

public class VideoInfo
{
    public int Id { get; set; }
    public string Path { get; set; } = "";
    public string Filename { get; set; } = "";
    public string Name { get; set; } = "";
    public string Ext { get; set; } = "";
    public long Size { get; set; }
    public string Mtime { get; set; } = "";
    public int FolderIndex { get; set; }
    public string FolderLabel { get; set; } = "";
}

public class FolderInfo
{
    public int Index { get; set; }
    public string Label { get; set; } = "";
    public string Path { get; set; } = "";
    public int Count { get; set; }
}

public class VideoScanner
{
    private List<VideoInfo> _videosCache = new();
    private List<FolderInfo> _foldersCache = new();
    private DateTime? _scannedAt;
    private Dictionary<string, string> _dirMtimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    private static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HomeAvServer");
    private static readonly string CacheFile = Path.Combine(CacheDir, "avplayer-cache.json");

    /// <summary>回收站目录（任意层级的 .trash）不参与 AvPlayer 索引。</summary>
    private static bool IsTrashPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var seg in path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(seg, ".trash", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public List<VideoInfo> GetVideos(int? folderIndex = null, long minSize = 0)
    {
        lock (_lock)
        {
            var list = _videosCache.AsEnumerable();
            if (folderIndex.HasValue && folderIndex >= 0)
            {
                list = list.Where(v => v.FolderIndex == folderIndex.Value);
            }
            if (minSize > 0)
            {
                list = list.Where(v => v.Size >= minSize);
            }
            return list.ToList();
        }
    }

    public List<FolderInfo> GetFolders()
    {
        lock (_lock)
        {
            return _foldersCache.ToList();
        }
    }

    public DateTime? GetScannedAt()
    {
        lock (_lock)
        {
            return _scannedAt;
        }
    }

    public VideoInfo? GetVideoById(int id)
    {
        lock (_lock)
        {
            if (id < 0 || id >= _videosCache.Count) return null;
            return _videosCache[id];
        }
    }

    public List<VideoInfo> SearchVideos(string? query, long minSize = 0)
    {
        if (string.IsNullOrWhiteSpace(query)) return new List<VideoInfo>();

        var trimmed = query.Trim();

        lock (_lock)
        {
            IEnumerable<VideoInfo> results;

            // Multi-ID mode: contains newline or comma
            if (trimmed.Contains('\n') || trimmed.Contains(','))
            {
                var ids = trimmed
                    .Split(new[] { '\n', ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => s.Length > 0)
                    .Select(s => s.ToLowerInvariant())
                    .ToList();

                results = _videosCache.Where(v =>
                {
                    var name = v.Name.ToLowerInvariant();
                    return ids.Any(id => name.StartsWith(id));
                });
            }
            else
            {
                // Prefix mode: case-insensitive prefix match
                var prefix = trimmed.ToLowerInvariant();
                results = _videosCache.Where(v =>
                    v.Name.ToLowerInvariant().StartsWith(prefix));
            }

            if (minSize > 0)
            {
                results = results.Where(v => v.Size >= minSize);
            }

            return results.ToList();
        }
    }

    public async Task ScanAsync()
    {
        var dirs = AvPlayerSetting.VideoDirectories;
        if (dirs == null || dirs.Count == 0)
        {
            // Try loading from cache
            LoadFromCache();
            return;
        }

        var allVideos = new List<VideoInfo>();
        var folders = new List<FolderInfo>();
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ext in Utility.VideoExtensionSet)
        {
            extensions.Add("." + ext);
        }

        // Build set of all configured directory paths for skip detection
        var allDirPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            if (Directory.Exists(dir.Path))
            {
                allDirPaths.Add(Path.GetFullPath(dir.Path));
            }
        }

        // Snapshot previous scan state for incremental reuse: directories whose mtime
        // is unchanged keep their cached file list instead of re-statting every file.
        IncrementalScanState scanState;
        lock (_lock)
        {
            scanState = new IncrementalScanState(
                _videosCache
                    .GroupBy(v => Path.GetDirectoryName(v.Path) ?? "", StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase),
                _dirMtimes);
        }

        for (int i = 0; i < dirs.Count; i++)
        {
            var dir = dirs[i];
            var dirPath = Path.GetFullPath(dir.Path);
            if (!Directory.Exists(dirPath))
            {
                Log.Debug($"AvPlayer scan: directory not found: {dirPath}");
                folders.Add(new FolderInfo
                {
                    Index = i,
                    Label = dir.Label,
                    Path = dirPath,
                    Count = 0
                });
                continue;
            }

            // Build skip paths: subdirectories that are also configured as separate video dirs
            var skipPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var otherPath in allDirPaths)
            {
                if (!string.Equals(otherPath, dirPath, StringComparison.OrdinalIgnoreCase) &&
                    otherPath.StartsWith(dirPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    skipPaths.Add(otherPath);
                }
            }

            Log.Debug($"AvPlayer scan: scanning {dir.Label} ({dirPath})...");
            var results = await Task.Run(() => WalkDir(dirPath, extensions, i, dir.Label, skipPaths, scanState));

            // Sort by path for stable IDs
            results.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.Ordinal));

            // 去重：缓存损坏/历史重复条目不应进入索引（同一路径只保留一条）
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deduped = new List<VideoInfo>(results.Count);
            foreach (var v in results)
            {
                if (IsTrashPath(v.Path)) continue;
                if (seenPaths.Add(v.Path)) deduped.Add(v);
            }
            results = deduped;

            allVideos.AddRange(results);
            folders.Add(new FolderInfo
            {
                Index = i,
                Label = dir.Label,
                Path = dirPath,
                Count = results.Count
            });

            Log.Debug($"AvPlayer scan: {dir.Label} -> {results.Count} videos");
        }

        // Assign global IDs
        for (int idx = 0; idx < allVideos.Count; idx++)
        {
            allVideos[idx].Id = idx;
        }

        lock (_lock)
        {
            _videosCache = allVideos;
            _foldersCache = folders;
            _dirMtimes = scanState.NewDirMtimes;
            _scannedAt = DateTime.UtcNow;
        }

        SaveToCache();
        Log.Debug($"AvPlayer scan complete: {allVideos.Count} videos, {folders.Count} folders");
    }

    private List<VideoInfo> WalkDir(string dirPath, HashSet<string> extensions,
        int folderIndex, string folderLabel, HashSet<string> skipPaths,
        IncrementalScanState state)
    {
        var results = new List<VideoInfo>();

        try
        {
            // Record this directory's mtime for the next incremental pass
            string curMtime = "";
            try
            {
                curMtime = Directory.GetLastWriteTimeUtc(dirPath).ToString("o");
            }
            catch
            {
                // Directory may have been deleted between enumeration and stat
            }
            state.NewDirMtimes[dirPath] = curMtime;

            // Incremental reuse: if this directory's mtime is unchanged since the last scan,
            // its file list (names + size + mtime) is unchanged, so reuse the cached entries
            // instead of re-enumerating and stat-ing every file. Subdirectories are still
            // walked, since a change deep in the tree does not update ancestors' mtimes.
            var reused = false;
            List<VideoInfo>? cachedFiles = null;
            if (curMtime.Length > 0 &&
                state.PrevDirMtimes.TryGetValue(dirPath, out var prevMtime) &&
                curMtime == prevMtime)
            {
                state.PrevByDir.TryGetValue(dirPath, out cachedFiles);
                reused = cachedFiles != null;
            }

            if (reused)
            {
                // 历史缓存可能含重复条目或 .trash 条目：复用前按路径去重并跳过回收站
                var reusedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var v in cachedFiles!)
                {
                    if (IsTrashPath(v.Path)) continue;
                    if (!reusedPaths.Add(v.Path)) continue;
                    v.FolderIndex = folderIndex;
                    v.FolderLabel = folderLabel;
                    results.Add(v);
                }
            }
            else
            {
                // Process files in current directory
                foreach (var filePath in Directory.EnumerateFiles(dirPath))
                {
                    var ext = Path.GetExtension(filePath);
                    if (extensions.Contains(ext))
                    {
                        try
                        {
                            var fi = new FileInfo(filePath);
                            results.Add(new VideoInfo
                            {
                                Path = filePath,
                                Filename = fi.Name,
                                Name = Path.GetFileNameWithoutExtension(fi.Name),
                                Ext = ext,
                                Size = fi.Length,
                                Mtime = fi.LastWriteTimeUtc.ToString("o"),
                                FolderIndex = folderIndex,
                                FolderLabel = folderLabel
                            });
                        }
                        catch
                        {
                            // Skip files that can't be accessed
                        }
                    }
                }
            }

            // Process subdirectories
            foreach (var subDir in Directory.EnumerateDirectories(dirPath))
            {
                var normalizedSubDir = Path.GetFullPath(subDir);
                if (IsTrashPath(normalizedSubDir))
                {
                    continue;
                }
                if (skipPaths.Contains(normalizedSubDir))
                {
                    continue;
                }

                try
                {
                    var subResults = WalkDir(normalizedSubDir, extensions, folderIndex, folderLabel, skipPaths, state);
                    results.AddRange(subResults);
                }
                catch
                {
                    // Skip directories that can't be accessed
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"AvPlayer scan error in {dirPath}: {ex.Message}");
        }

        return results;
    }

    private void SaveToCache()
    {
        try
        {
            if (!Directory.Exists(CacheDir))
            {
                Directory.CreateDirectory(CacheDir);
            }

            lock (_lock)
            {
                var cache = new
                {
                    videos = _videosCache,
                    folders = _foldersCache,
                    dirMtimes = _dirMtimes,
                    scannedAt = _scannedAt?.ToString("o")
                };
                var json = JsonSerializer.Serialize(cache, new JsonSerializerOptions
                {
                    WriteIndented = false
                });
                File.WriteAllText(CacheFile, json);
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"AvPlayer cache save error: {ex.Message}");
        }
    }

    /// <summary>单个新文件（如字幕生成的 -C.mkv）直接加入扫描缓存，避免全量重扫。</summary>
    public void AddOrUpdateFile(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            var ext = Path.GetExtension(filePath);
            if (string.IsNullOrEmpty(ext) || !Utility.VideoExtensionSet.Contains(ext.TrimStart('.'))) return;
            var full = Path.GetFullPath(filePath);
            if (IsTrashPath(full)) return;
            var fi = new FileInfo(full);
            if (!fi.Exists) return;
            var dirs = AvPlayerSetting.VideoDirectories;
            AvPlayerDirectory? match = null;
            foreach (var d in dirs)
            {
                if (string.IsNullOrWhiteSpace(d.Path)) continue;
                var root = Path.GetFullPath(d.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    if (match == null || root.Length > Path.GetFullPath(match.Path).Length) match = d;
                }
            }
            if (match == null) return;
            var folderIndex = dirs.IndexOf(match);
            lock (_lock)
            {
                var existing = _videosCache.FirstOrDefault(v => string.Equals(v.Path, full, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.Size = fi.Length;
                    existing.Mtime = fi.LastWriteTimeUtc.ToString("o");
                }
                else
                {
                    _videosCache.Add(new VideoInfo
                    {
                        Id = _videosCache.Count,
                        Path = full,
                        Filename = fi.Name,
                        Name = Path.GetFileNameWithoutExtension(fi.Name),
                        Ext = ext,
                        Size = fi.Length,
                        Mtime = fi.LastWriteTimeUtc.ToString("o"),
                        FolderIndex = folderIndex,
                        FolderLabel = match.Label
                    });
                    if (folderIndex >= 0 && folderIndex < _foldersCache.Count)
                        _foldersCache[folderIndex].Count++;
                }
            }
            SaveToCache();
        }
        catch (Exception ex) { Log.Debug($"AvPlayer cache add error: {ex.Message}"); }
    }

    /// <summary>从扫描缓存直接移除已删除文件（返回是否移除）。</summary>
    public bool RemoveFile(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            var full = Path.GetFullPath(filePath);
            lock (_lock)
            {
                var removed = _videosCache.RemoveAll(v => string.Equals(v.Path, full, StringComparison.OrdinalIgnoreCase));
                if (removed == 0) return false;
                for (var i = 0; i < _videosCache.Count; i++) _videosCache[i].Id = i;
                foreach (var f in _foldersCache)
                    f.Count = _videosCache.Count(v => v.FolderIndex == f.Index);
            }
            SaveToCache();
            return true;
        }
        catch (Exception ex) { Log.Debug($"AvPlayer cache remove error: {ex.Message}"); return false; }
    }

    public bool LoadFromCache()
    {
        try
        {
            if (!File.Exists(CacheFile)) return false;

            var json = File.ReadAllText(CacheFile);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("videos", out var videosEl) ||
                !root.TryGetProperty("folders", out var foldersEl) ||
                !root.TryGetProperty("scannedAt", out var scannedAtEl))
            {
                return false;
            }

            var videos = JsonSerializer.Deserialize<List<VideoInfo>>(videosEl.GetRawText());
            var folders = JsonSerializer.Deserialize<List<FolderInfo>>(foldersEl.GetRawText());
            var scannedAtStr = scannedAtEl.GetString();

            if (videos == null || folders == null) return false;

            // 清理历史坏缓存：去掉 .trash 条目与重复路径，并按列表顺序重排 ID（GetVideoById 按索引取）。
            var rawCount = videos.Count;
            var cleanVideos = new List<VideoInfo>(rawCount);
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in videos)
            {
                if (string.IsNullOrEmpty(v.Path) || IsTrashPath(v.Path)) continue;
                if (!seenPaths.Add(v.Path)) continue;
                v.Id = cleanVideos.Count;
                cleanVideos.Add(v);
            }
            foreach (var f in folders)
            {
                f.Count = cleanVideos.Count(v => v.FolderIndex == f.Index);
            }
            if (cleanVideos.Count != rawCount)
            {
                Log.Debug($"AvPlayer cache cleaned: {rawCount} -> {cleanVideos.Count} videos (removed trash/duplicates)");
            }
            videos = cleanVideos;

            var dirMtimes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("dirMtimes", out var dirMtimesEl))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(dirMtimesEl.GetRawText());
                if (parsed != null)
                {
                    dirMtimes = new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
                }
            }

            lock (_lock)
            {
                _videosCache = videos;
                _foldersCache = folders;
                _dirMtimes = dirMtimes;
                _scannedAt = DateTime.TryParse(scannedAtStr, out var dt) ? dt : DateTime.UtcNow;
            }

            Log.Debug($"AvPlayer cache loaded: {videos.Count} videos, {folders.Count} folders");
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"AvPlayer cache load error: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 增量扫描状态（§2.3-4）：封装 WalkDir 三字典参数。
    /// 上一轮按目录分组的文件列表 + 上一轮 mtime 快照（只读），本轮 mtime 收集（贯穿递归写入）。
    /// </summary>
    private class IncrementalScanState
    {
        public Dictionary<string, List<VideoInfo>> PrevByDir { get; }

        public Dictionary<string, string> PrevDirMtimes { get; }

        public Dictionary<string, string> NewDirMtimes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IncrementalScanState(Dictionary<string, List<VideoInfo>> prevByDir, Dictionary<string, string> prevDirMtimes)
        {
            PrevByDir = prevByDir;
            // 快照复制：prevDirMtimes 指向 _dirMtimes，扫描期间其它线程可能写入（lock 外），
            // 必须在此隔离，保证本次扫描读的是固定的上一轮状态。
            PrevDirMtimes = new Dictionary<string, string>(prevDirMtimes, StringComparer.OrdinalIgnoreCase);
        }
    }
}