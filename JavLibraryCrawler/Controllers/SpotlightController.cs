using JavLibraryCrawler.Services;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Concurrent;

namespace JavLibraryCrawler.Controllers;

/// <summary>桌面壳 Spotlight 风格番号模糊搜索（server 端本地 AV 索引）。</summary>
[ApiController]
[Route("api/[controller]")]
public class SpotlightController : ControllerBase
{
    private sealed class CandidateSnapshot
    {
        public long BuiltAtMs { get; init; }
        public SpotlightCandidate[] Candidates { get; init; } = Array.Empty<SpotlightCandidate>();
    }

    private static readonly SemaphoreSlim SnapshotLock = new(1, 1);
    private static CandidateSnapshot? Snapshot;
    private static readonly ConcurrentDictionary<string, (string Cover, long ExpiresAtMs)> CoverCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan SnapshotTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CoverTtl = TimeSpan.FromMinutes(10);

    private readonly AvFileIndexService _index;
    private readonly DatabaseService _database;
    private readonly ILogger<SpotlightController> _logger;

    public SpotlightController(
        AvFileIndexService index,
        DatabaseService database,
        ILogger<SpotlightController> logger)
    {
        _index = index;
        _database = database;
        _logger = logger;
    }

    public sealed class SpotlightSearchRequest
    {
        public string Query { get; set; } = "";
        public int? Limit { get; set; }
    }

    [HttpPost("search")]
    public async Task<IActionResult> Search([FromBody] SpotlightSearchRequest? request)
    {
        var query = (request?.Query ?? "").Trim();
        if (query.Length == 0) return Ok(new { query, matches = Array.Empty<object>() });
        var limit = Math.Clamp(request?.Limit ?? SpotlightFuzzyMatcher.MaxResults, 1, SpotlightFuzzyMatcher.MaxResults);

        try
        {
            var candidates = await GetCandidatesAsync();
            var ranked = SpotlightFuzzyMatcher.Search(candidates, query, limit);

            var covers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var codes = ranked.Select(m => m.Code).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (codes.Count > 0)
            {
                var now = Environment.TickCount64;
                var missing = new List<string>();
                foreach (var code in codes)
                {
                    if (CoverCache.TryGetValue(code, out var cached) && cached.ExpiresAtMs > now)
                    {
                        if (!string.IsNullOrWhiteSpace(cached.Cover)) covers[code] = cached.Cover;
                    }
                    else missing.Add(code);
                }
                if (missing.Count > 0)
                {
                    try
                    {
                        var videos = await _database.GetVideosByCodes(missing);
                        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var video in videos)
                        {
                            var code = (video.Code ?? "").Trim().ToUpperInvariant();
                            var cover = !string.IsNullOrWhiteSpace(video.PicUrl) ? video.PicUrl : video.CoverImage;
                            if (code.Length > 0 && !string.IsNullOrWhiteSpace(cover)) found[code] = cover!;
                        }
                        foreach (var code in missing)
                        {
                            var cover = found.TryGetValue(code, out var value) ? value : "";
                            CoverCache[code] = (cover, now + (long)CoverTtl.TotalMilliseconds);
                            if (cover.Length > 0) covers[code] = cover;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Spotlight 封面元数据查询失败，继续使用本地同名封面");
                    }
                }
            }

            return Ok(new
            {
                query,
                matches = ranked.Select(m => new
                {
                    code = m.Code,
                    fileName = m.FileName,
                    file = m.File,
                    fileSize = m.FileSize,
                    score = m.Score,
                    cover = covers.TryGetValue(m.Code, out var cover) ? cover : ""
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spotlight 模糊搜索失败");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "读取本地 AV 索引失败：" + ex.Message });
        }
    }

    private async Task<SpotlightCandidate[]> GetCandidatesAsync()
    {
        var current = Volatile.Read(ref Snapshot);
        var now = Environment.TickCount64;
        if (current != null && now - current.BuiltAtMs < (long)SnapshotTtl.TotalMilliseconds)
            return current.Candidates;

        await SnapshotLock.WaitAsync();
        try
        {
            current = Volatile.Read(ref Snapshot);
            now = Environment.TickCount64;
            if (current != null && now - current.BuiltAtMs < (long)SnapshotTtl.TotalMilliseconds)
                return current.Candidates;

            var entries = await _index.GetEntriesAsync(AvFileSources.Everything);
            var candidates = entries.Select(e => new SpotlightCandidate
            {
                Code = e.Code ?? "",
                FileName = string.IsNullOrWhiteSpace(e.FileName) ? Path.GetFileName(e.Path ?? "") : e.FileName,
                FilePath = e.Path ?? "",
                FileSize = e.FileSize
            }).ToArray();
            Volatile.Write(ref Snapshot, new CandidateSnapshot { BuiltAtMs = Environment.TickCount64, Candidates = candidates });
            return candidates;
        }
        finally
        {
            SnapshotLock.Release();
        }
    }
}
