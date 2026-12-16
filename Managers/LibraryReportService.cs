using Managers.Helper;
using JavLibraryCrawler;
using JavLibraryCrawler.Models;
using JavLibraryCrawler.Services;

namespace Managers;

/// <summary>
/// 本地报表 + 115 网盘报表（只读 Redis avfiles 索引，不再扫描磁盘 / 不再上传 txt）：
/// - 本地报表：读 Redis avfiles 的 everything 来源（Everything 扫描的本地盘数据）；
/// - 115 报表：读 Redis avfiles 的 115 来源（115 根目录 av 文件夹递归扫描数据）；
/// 两者都用同一个聚合核心：按番号/前缀/演员/类型/制作商/发行商/导演/发行年份统计，
/// 元数据从爬虫库（PostgreSQL）按番号查询。只读计算，不改文件、配置和 Redis。
/// </summary>
public static class LibraryReportService
{
    private const int TopLimit = 50;
    private const int LargestLimit = 20;
    private const int CodeChunkSize = 1000;

    public sealed class ReportLine
    {
        public string Name { get; set; }
        public int Count { get; set; }
    }

    public sealed class PrefixLine
    {
        public string Prefix { get; set; }
        public int Files { get; set; }
        public int Codes { get; set; }
        public long Size { get; set; }
    }

    public sealed class DriveLine
    {
        public string Letter { get; set; }
        public int Files { get; set; }
        public long Size { get; set; }
    }

    public sealed class YearLine
    {
        public int Year { get; set; }
        public int Count { get; set; }
    }

    public sealed class BigFileLine
    {
        public string Name { get; set; }
        public string Code { get; set; }
        public long Size { get; set; }
    }

    public sealed class LibraryReport
    {
        public string GeneratedAt { get; set; }
        public int TotalFiles { get; set; }
        public int UniqueCodes { get; set; }
        public int FilesNoCode { get; set; }
        public int FilesDbMatched { get; set; }
        public long TotalSizeBytes { get; set; }
        public string TotalSizeStr { get; set; }
        public List<string> OfflineDrives { get; set; } = new List<string>();
        // 兼容旧字段（115 上传时代遗留）：现在不再上传，115 报表里 ParsedLines = Redis 条目数
        public int ParsedLines { get; set; }
        public int SkippedNonVideoLines { get; set; }
        public List<ReportLine> ByFolder { get; set; } = new List<ReportLine>();
        public List<DriveLine> ByDrive { get; set; } = new List<DriveLine>();
        public List<PrefixLine> TopPrefixes { get; set; } = new List<PrefixLine>();
        public List<ReportLine> TopActors { get; set; } = new List<ReportLine>();
        public List<ReportLine> TopGenres { get; set; } = new List<ReportLine>();
        public List<ReportLine> TopStudios { get; set; } = new List<ReportLine>();
        public List<ReportLine> TopPublishers { get; set; } = new List<ReportLine>();
        public List<ReportLine> TopDirectors { get; set; } = new List<ReportLine>();
        public List<YearLine> ByReleaseYear { get; set; } = new List<YearLine>();
        public List<BigFileLine> LargestFiles { get; set; } = new List<BigFileLine>();
    }

    // ───────────────────────────── 本地报表（Redis everything 来源） ─────────────────────────────

    public static Task<LibraryReport> ComputeAsync() => ComputeFromRedisAsync(AvFileSources.Everything);

    // ───────────────────────────── 115 报表（Redis 115 来源） ─────────────────────────────

    public static Task<LibraryReport> Compute115Async() => ComputeFromRedisAsync(AvFileSources.D115);

    // ───────────────────────────── 公共：读 Redis 索引 + 聚合 ─────────────────────────────

    private static async Task<LibraryReport> ComputeFromRedisAsync(string source)
    {
        var index = JavLibraryServices.AvFiles
            ?? throw new InvalidOperationException("AV 文件索引服务不可用（Redis 未初始化）");
        var entries = await index.GetEntriesAsync(source);
        var isLocal = string.Equals(source, AvFileSources.Everything, StringComparison.OrdinalIgnoreCase);

        var report = new LibraryReport
        {
            GeneratedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            TotalFiles = entries.Count,
            TotalSizeBytes = entries.Sum(e => e.FileSize),
            TotalSizeStr = Utility.GetAutoSizeString(entries.Sum(e => e.FileSize), 1),
            ParsedLines = isLocal ? 0 : entries.Count,
            SkippedNonVideoLines = 0
        };

        if (isLocal)
        {
            report.ByFolder = entries
                .GroupBy(e => string.IsNullOrWhiteSpace(e.FolderName) ? "-" : FormatFolderLabel(e.FolderName))
                .Select(g => new ReportLine { Name = g.Key, Count = g.Count() })
                .OrderByDescending(x => x.Count)
                .ToList();
            report.ByDrive = entries
                .GroupBy(e => string.IsNullOrWhiteSpace(e.DriveLetter) ? "?" : e.DriveLetter.ToUpperInvariant())
                .Select(g => new DriveLine { Letter = g.Key, Files = g.Count(), Size = g.Sum(x => x.FileSize) })
                .OrderByDescending(x => x.Files)
                .ToList();
        }
        else
        {
            // 115 没有盘符维度，按目录路径（如 AV/FIN/1）分组
            report.ByFolder = entries
                .GroupBy(e => string.IsNullOrWhiteSpace(e.Path) ? "-" : e.Path)
                .Select(g => new ReportLine { Name = g.Key, Count = g.Count() })
                .OrderByDescending(x => x.Count)
                .ToList();
            report.ByDrive = new List<DriveLine>();
        }

        report.LargestFiles = entries
            .OrderByDescending(e => e.FileSize)
            .Take(LargestLimit)
            .Select(e => new BigFileLine
            {
                Name = e.FileName,
                Code = (e.Code ?? "").ToUpperInvariant(),
                Size = e.FileSize
            })
            .ToList();

        var named = entries
            .Select(e => (Code: (e.Code ?? "").ToUpperInvariant(), Name: e.FileName))
            .ToList();
        var codeTotalSize = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Code))
            .GroupBy(e => e.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key.ToUpperInvariant(), g => g.Sum(x => x.FileSize), StringComparer.OrdinalIgnoreCase);

        await FillAggregatesAsync(report, named, codeTotalSize);
        return report;
    }

    private static string FormatFolderLabel(string folder)
    {
        var f = folder.Trim();
        if (f.Length == 0) return "-";
        return char.ToUpperInvariant(f[0]) + f[1..];
    }

    /// <summary>
    /// 番号/前缀/演员/类型/制作商/发行商/导演/发行年份 的聚合（本地与 115 共用）。
    /// named = 每个文件一条（番号 + 文件名）；codeTotalSize 供前缀大小统计（115 也有大小）。
    /// </summary>
    private static async Task FillAggregatesAsync(
        LibraryReport report,
        List<(string Code, string Name)> named,
        Dictionary<string, long> codeTotalSize)
    {
        var byCode = named
            .Where(x => x.Code.Length > 0)
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { Code = g.Key.ToUpperInvariant(), Items = g.ToList() })
            .ToList();

        report.UniqueCodes = byCode.Count;
        report.FilesNoCode = named.Count(x => x.Code.Length == 0);

        // DB 元数据（只查文件上实际出现的番号；分批走 code 索引，避免一次传几万个参数/全表扫描）
        var distinctCodes = byCode.Select(x => x.Code).ToList();
        var videoByCode = new Dictionary<string, Video>(StringComparer.OrdinalIgnoreCase);
        var db = JavLibraryServices.Database;
        if (db != null && distinctCodes.Count > 0)
        {
            for (int i = 0; i < distinctCodes.Count; i += CodeChunkSize)
            {
                var chunk = distinctCodes.Skip(i).Take(CodeChunkSize).ToList();
                var part = await db.GetVideosByCodes(chunk);
                foreach (var v in part)
                {
                    if (string.IsNullOrWhiteSpace(v.Code)) continue;
                    var key = v.Code.Trim().ToUpperInvariant();
                    if (!videoByCode.ContainsKey(key)) videoByCode[key] = v;
                }
            }
        }
        report.FilesDbMatched = named.Count(x => x.Code.Length > 0 && videoByCode.ContainsKey(x.Code));

        // 数量最多的番号【前缀】（VDD-100 → VDD）：按文件数排序，附独立番号数
        report.TopPrefixes = byCode
            .GroupBy(x => PrefixOf(x.Code), StringComparer.OrdinalIgnoreCase)
            .Select(g => new PrefixLine
            {
                Prefix = g.Key.ToUpperInvariant(),
                Files = g.Sum(x => x.Items.Count),
                Codes = g.Count(),
                Size = g.Sum(x => codeTotalSize.TryGetValue(x.Code, out var s) ? s : 0L)
            })
            .OrderByDescending(x => x.Files)
            .ThenByDescending(x => x.Size)
            .Take(TopLimit)
            .ToList();

        var matchedCodes = byCode.Select(x => x.Code).ToList();
        report.TopActors = CountNames(matchedCodes, videoByCode, v => v.Actors).Take(TopLimit).ToList();
        report.TopGenres = CountNames(matchedCodes, videoByCode, v => v.Genres).Take(TopLimit).ToList();
        report.TopStudios = CountNames(matchedCodes, videoByCode, v => SingleList(v.Studio)).Take(TopLimit).ToList();
        report.TopPublishers = CountNames(matchedCodes, videoByCode, v => SingleList(v.Publisher)).Take(TopLimit).ToList();
        report.TopDirectors = CountNames(matchedCodes, videoByCode, v => SingleList(v.Director)).Take(TopLimit).ToList();

        // 按发行年份（降序）
        var yearCounts = new SortedDictionary<int, int>();
        foreach (var code in matchedCodes)
        {
            if (!videoByCode.TryGetValue(code, out var v) || !v.ReleaseDate.HasValue) continue;
            var year = v.ReleaseDate.Value.Year;
            yearCounts[year] = yearCounts.TryGetValue(year, out var c) ? c + 1 : 1;
        }
        report.ByReleaseYear = yearCounts
            .OrderByDescending(kv => kv.Key)
            .Select(kv => new YearLine { Year = kv.Key, Count = kv.Value })
            .ToList();
    }

    /// <summary>对每个番号统计一次某项（演员/分类/制作商…）出现的次数，按次数降序。</summary>
    private static IEnumerable<ReportLine> CountNames(
        List<string> codes,
        Dictionary<string, Video> videoByCode,
        Func<Video, List<string>> selector)
    {
        var counter = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in codes)
        {
            if (!videoByCode.TryGetValue(code, out var v)) continue;
            var names = selector(v) ?? new List<string>();
            foreach (var name in names)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var key = name.Trim();
                counter[key] = counter.TryGetValue(key, out var c) ? c + 1 : 1;
            }
        }
        return counter
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new ReportLine { Name = kv.Key, Count = kv.Value });
    }

    private static List<string> SingleList(string value)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(value)) list.Add(value.Trim());
        return list;
    }

    /// <summary>番号前缀：取首个 "-" 之前的部分（VDD-100 → VDD）。</summary>
    private static string PrefixOf(string code)
    {
        var idx = code.IndexOf('-');
        return (idx > 0 ? code.Substring(0, idx) : code).Trim();
    }
}
