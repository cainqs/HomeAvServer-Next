using System.Security.Cryptography;
using System.Text;
using JavLibraryCrawler;
using JavLibraryCrawler.Services;
using Managers.Helper;
using Managers.Settings;

namespace HomeAvServer.AvPlayer;

public sealed class MovieEntry
{
    public string Id = "";
    public string Code = "";
    public string DisplayTitle = "";
    public string Path = "";
    public string Container = "";
    public string CoverLocalPath = "";
    public string CoverRemoteUrl = "";
    public long SizeBytes;
    public string ParentFolderId = "";
    public int IndexNumber;
    public List<string> Actors = new();
    public List<string> Genres = new();
    public string Director = "";
    public string Publisher = "";
    public string Studio = "";
    public int? ProductionYear;
    public bool HasLocalCover;
}

public sealed class FolderEntry
{
    public string Id = "";
    public string Label = "";
    public string Name = "";
    public string Path = "";
    public List<MovieEntry> Movies = new();
}

public sealed class CatalogSnapshot
{
    public const string LibraryId = "2bc5f2f5-1a7e-4c8f-9b1d-5c0a00000001";
    public const string UserId = "2bc5f2f5-1a7e-4c8f-9b1d-5c0a00000002";
    public const string ServerId = "2bc5f2f5-1a7e-4c8f-9b1d-5c0a00000003";

    public List<FolderEntry> Folders = new();
    public List<MovieEntry> AllMovies = new();
    public Dictionary<string, MovieEntry> MovieById = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DatabaseService.VideoSummary> MetadataByCode = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<MovieEntry>> ActorsIndex = new(StringComparer.OrdinalIgnoreCase);
    public List<string> SortedActorNames = new();
}

/// <summary>
/// Jellyfin catalog：启动时把「已扫描的视频文件」与「DB 全量元数据」join 成一个内存快照，
/// 请求期零 DB、零磁盘枚举。定时重扫文件（复用 AvPlayer scanner 缓存），元数据按需重载。
/// </summary>
public static class JellyfinCatalog
{
    private static CatalogSnapshot? _snapshot;
    private static long _metadataLoadedTicks;
    private static readonly object _lock = new();

    public static CatalogSnapshot? Current => _snapshot;

    private static bool IsUnderAny(string path, List<string> dirs)
    {
        var p = path.Replace('\\', '/').TrimEnd('/');
        foreach (var d0 in dirs)
        {
            if (string.IsNullOrWhiteSpace(d0)) continue;
            var d = d0.Replace('\\', '/').TrimEnd('/');
            if (p.Equals(d, StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(d + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static async Task BuildAsync(bool reloadMetadata, CancellationToken ct)
    {
        var snapshot = new CatalogSnapshot();

        // 1) 元数据字典（全量 VideoSummary，一次载入，带超时保护；DB 不可用则空降级）
        var metadata = reloadMetadata
            ? await LoadMetadataAsync(ct)
            : (_snapshot != null ? _snapshot.MetadataByCode : new Dictionary<string, DatabaseService.VideoSummary>());
        if (metadata.Count > 0) snapshot.MetadataByCode = metadata;

        // 2) 文件来源：复用 AvPlayer 已扫好的缓存，不重扫磁盘
        var scanner = AvPlayerService.CurrentScanner;
        var folders = scanner?.GetFolders() ?? new List<FolderInfo>();
        var videos = scanner?.GetVideos() ?? new List<VideoInfo>();

        var folderMap = new Dictionary<int, FolderEntry>();
        foreach (var f in folders)
        {
            // 只保留 keep/fin（大小写不敏感）媒体文件夹，排除 Renamed/RemoveFolder/Download 等管理目录
            var folderName = f.Label.Contains('/') ? f.Label.Substring(f.Label.IndexOf('/') + 1) : f.Label;
            if (!folderName.Equals("keep", StringComparison.OrdinalIgnoreCase) && !folderName.Equals("fin", StringComparison.OrdinalIgnoreCase))
                continue;

            // 可配置白名单：Jellyfin:Directories 非空时只暴露这些目录下的文件夹
            if (JellyfinSetting.Directories.Count > 0 && !IsUnderAny(f.Path, JellyfinSetting.Directories))
                continue;

            var fe = new FolderEntry
            {
                Id = StableId("folder:" + f.Path),
                Label = f.Label,
                Name = f.Label,
                Path = f.Path,
            };
            folderMap[f.Index] = fe;
            snapshot.Folders.Add(fe);
        }

        // 3) 视频 → MovieEntry，join 元数据（仅处理 keep/fin 文件夹内的视频）
        foreach (var v in videos)
        {
            if (!folderMap.TryGetValue(v.FolderIndex, out var fe)) continue; // 非 keep/fin 跳过

            var code = Utility.AvCodeRegex.Match(v.Name).Value.ToUpperInvariant();
            if (code.Length == 0) code = v.Name;

            snapshot.MetadataByCode.TryGetValue(code, out var meta);

            var title = string.IsNullOrWhiteSpace(meta?.Title) ? code : meta.Title!;
            var me = new MovieEntry
            {
                Id = StableId(v.Path),
                Code = code,
                DisplayTitle = title,
                Path = v.Path,
                Container = v.Ext.TrimStart('.'),
                SizeBytes = v.Size,
                CoverLocalPath = Path.ChangeExtension(v.Path, ".jpg"),
                CoverRemoteUrl = meta?.CoverImage ?? "",
                Actors = meta?.Actors ?? new List<string>(),
                Director = meta?.Director ?? "",
                Publisher = meta?.Publisher ?? "",
                Studio = meta?.Studio ?? "",
                ProductionYear = meta?.ReleaseDate?.Year,
                // 构建期不做磁盘探测：1.7 万部 × 2 次 SMB stat 会拖慢建库约 10 秒（Infuse 此时扫会索引失败）。
                // 图片端点按需本地→远程回退，所以这里乐观置 true 即可。
                HasLocalCover = true,
                ParentFolderId = fe.Id,
            };
            me.IndexNumber = fe.Movies.Count + 1;
            fe.Movies.Add(me);
            snapshot.AllMovies.Add(me);
            snapshot.MovieById[me.Id] = me;
            snapshot.MovieById[me.Code] = me; // 也支持按番号查
        }

        // 4) 全量电影按番号排序（SortName 语义）
        snapshot.AllMovies.Sort((a, b) => string.Compare(a.Code, b.Code, StringComparison.OrdinalIgnoreCase));
        foreach (var f in snapshot.Folders)
            f.Movies.Sort((a, b) => string.Compare(a.Code, b.Code, StringComparison.OrdinalIgnoreCase));

        // 过滤空文件夹（如配置了但盘上无内容的 fin），避免 Infuse 处理空文件夹异常
        snapshot.Folders = snapshot.Folders.Where(f => f.Movies.Count > 0).ToList();

        // 5) 构建演员索引（演员名 → 其出演的电影）
        foreach (var m in snapshot.AllMovies)
        {
            foreach (var a in m.Actors)
            {
                if (string.IsNullOrWhiteSpace(a)) continue;
                if (!snapshot.ActorsIndex.TryGetValue(a, out var list))
                {
                    list = new List<MovieEntry>();
                    snapshot.ActorsIndex[a] = list;
                }
                list.Add(m);
            }
        }
        snapshot.SortedActorNames = snapshot.ActorsIndex.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        _snapshot = snapshot;
    }

    private static async Task<Dictionary<string, DatabaseService.VideoSummary>> LoadMetadataAsync(CancellationToken ct)
    {
        var dict = new Dictionary<string, DatabaseService.VideoSummary>(StringComparer.OrdinalIgnoreCase);
        var db = JavLibraryServices.Database;
        if (db == null) return dict;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var list = await db.GetAllVideosSummary().WaitAsync(cts.Token);
            foreach (var v in list)
            {
                var code = (v.Code ?? "").Trim().ToUpperInvariant();
                if (code.Length == 0) continue;
                if (!dict.ContainsKey(code)) dict[code] = v;
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"[Jellyfin] 元数据载入失败（降级为番号标题）: {ex.Message}");
        }
        return dict;
    }

    /// <summary>稳定 UUID：sha1(input) 前 32 hex → 8-4-4-4-12，重启/重扫不变。</summary>
    public static string StableId(string input)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(input));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        var h = hex.Substring(0, 32);
        return $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..32]}";
    }
}