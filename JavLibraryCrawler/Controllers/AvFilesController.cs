using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Controllers;

/// <summary>
/// AV 文件索引（Redis avfiles:*）：状态查询、按番号查询、手动触发扫描。
/// 数据由 <see cref="AvFileSyncService"/> 在爬虫启动时及每 2 小时写入（Everything 本地 + 115 网盘）。
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class AvFilesController : ControllerBase
{
    private readonly AvFileIndexService _index;
    private readonly AvFileSyncService _sync;
    private readonly ILogger<AvFilesController> _logger;

    public AvFilesController(AvFileIndexService index, AvFileSyncService sync, ILogger<AvFilesController> logger)
    {
        _index = index;
        _sync = sync;
        _logger = logger;
    }

    /// <summary>索引状态：Redis 连接、各来源条目数、最近一次扫描结果、是否正在扫描。</summary>
    [HttpGet("status")]
    public async Task<ActionResult> GetStatus()
    {
        var status = await _index.GetStatusAsync();
        return Ok(new
        {
            status.RedisConnected,
            status.Error,
            status.ByCodeCount,
            status.Sources,
            scanning = new
            {
                everything = _sync.IsScanning(AvFileSources.Everything),
                d115 = _sync.IsScanning(AvFileSources.D115)
            },
            intervalHours = AvFileSyncService.Interval.TotalHours,
            targetDrives = CrawlerSetting.EverythingTargetDrives,
            targetFolders = CrawlerSetting.EverythingTargetFolders
        });
    }

    /// <summary>按番号查询索引条目（不传 source 则返回 everything + 115 全部来源）。</summary>
    [HttpGet("check")]
    public async Task<ActionResult> Check([FromQuery] string? code, [FromQuery] string? source = null)
    {
        if (string.IsNullOrWhiteSpace(code))
            return BadRequest(new { error = "code is required" });

        var normalized = FavoriteCode.Normalize(code);
        var map = await _index.LookupAsync(new[] { code }, string.IsNullOrWhiteSpace(source) ? null : source.Trim());
        var matches = map.TryGetValue(normalized, out var list) ? list : new List<AvFileEntry>();

        return Ok(new
        {
            code = code.Trim(),
            normalized,
            count = matches.Count,
            sources = new
            {
                everything = matches.Count(e => string.Equals(e.Source, AvFileSources.Everything, StringComparison.OrdinalIgnoreCase)),
                d115 = matches.Count(e => string.Equals(e.Source, AvFileSources.D115, StringComparison.OrdinalIgnoreCase))
            },
            matches
        });
    }

    /// <summary>批量判断一批番号在本地索引（source=everything）中是否存在；供 115 扩展云下载页角标使用。</summary>
    [HttpPost("local-exists")]
    public async Task<ActionResult> LocalExists([FromBody] LocalExistsRequest? req)
    {
        var codes = (req?.Codes ?? new List<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (codes.Count == 0) return Ok(new { ok = true, existing = Array.Empty<string>(), results = new Dictionary<string, object>() });

        var map = await _index.LookupAsync(codes, AvFileSources.Everything);
        var existing = new List<string>();
        var results = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in codes)
        {
            var norm = FavoriteCode.Normalize(code);
            if (norm.Length > 0 && map.TryGetValue(norm, out var list) && list.Count > 0)
            {
                existing.Add(code);
                results[norm] = new
                {
                    files = list.Select(e => new
                    {
                        fileName = e.FileName,
                        fileSize = e.FileSize,
                        path = e.Path,
                        driveLetter = e.DriveLetter,
                    }).ToList()
                };
            }
        }
        return Ok(new { ok = true, existing, results });
    }

    /// <summary>
    /// 导出当前索引中的全部 AV 明细（source=everything|115）。
    /// 本地与 115 使用完全相同的 CSV 列：文件名/大小/番号/前缀/格式/来源/路径或目录。
    /// </summary>
    [HttpGet("export")]
    public async Task<ActionResult> Export([FromQuery] string? source = null)
    {
        var src = (source ?? "").Trim().ToLowerInvariant();
        if (src == "local") src = AvFileSources.Everything;
        if (src != AvFileSources.Everything && src != AvFileSources.D115)
            return BadRequest(new { error = "source 支持 everything（本地）或 115" });

        try
        {
            var entries = await _index.GetEntriesAsync(src);
            var bytes = AvFileCsvExporter.BuildCsv(entries, src);
            var tag = src == AvFileSources.D115 ? "115" : "local";
            var fileName = $"homeav-{tag}-av-{DateTime.Now:yyyyMMdd-HHmmss}.csv";
            return File(bytes, "text/csv; charset=utf-8", fileName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "导出 AV 明细失败（{Source}）", src);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "读取 AV 索引失败：" + ex.Message });
        }
    }

    /// <summary>
    /// 手动触发扫描。source=all|everything|115；wait=false（默认）后台执行立即返回，wait=true 等待完成并返回结果。
    /// allowShrink=true 表示用户已确认本次完整扫描结果可以删除旧缓存中未出现的条目；默认仍启用缩量保护。
    /// </summary>
    [HttpPost("sync")]
    public async Task<ActionResult> TriggerSync(
        [FromQuery] string? source = null, [FromQuery] bool wait = false, [FromQuery] bool allowShrink = false)
    {
        var src = (source ?? "all").Trim().ToLowerInvariant();
        if (src != "all" && src != AvFileSources.Everything && src != AvFileSources.D115)
            return BadRequest(new { error = "source 支持 all | everything | 115" });

        var sources = src == "all" ? AvFileSources.All : new[] { src };

        if (!wait)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.WhenAll(sources.Select(s =>
                        _sync.ScanSourceAsync(s, "手动触发", CancellationToken.None, allowShrink)));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "手动 AV 文件同步异常");
                }
            });
            return Ok(new { started = true, sources });
        }

        var outcomes = new List<ScanOutcome>();
        foreach (var s in sources)
        {
            outcomes.Add(await _sync.ScanSourceAsync(s, "手动触发（等待）", allowShrink: allowShrink));
        }
        return Ok(new { started = true, outcomes });
    }
}

public class LocalExistsRequest
{
    public List<string>? Codes { get; set; }
}
