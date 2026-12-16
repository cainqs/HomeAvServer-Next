using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Models;
using JavLibraryCrawler.Services;
using System.Text.Json;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DatabaseController : ControllerBase
{
    private readonly DatabaseService _databaseService;
    private readonly ILogger<DatabaseController> _logger;

    public DatabaseController(DatabaseService databaseService, ILogger<DatabaseController> logger)
    {
        _databaseService = databaseService;
        _logger = logger;
    }

    /// <summary>
    /// 获取所有视频（分页）
    /// </summary>
    [HttpGet("videos")]
    public async Task<ActionResult<List<Video>>> GetAllVideos([FromQuery] int limit = 100, [FromQuery] int offset = 0)
    {
        var videos = await _databaseService.GetAllVideos(limit, offset);
        return Ok(videos);
    }

    /// <summary>
    /// 按番号查询
    /// </summary>
    [HttpGet("videos/search/{code}")]
    public async Task<ActionResult<List<Video>>> SearchByCode(string code)
    {
        var videos = await _databaseService.SearchByCode(code);
        return Ok(videos);
    }

    /// <summary>
    /// 按演员查询
    /// </summary>
    [HttpGet("videos/actor/{actorName}")]
    public async Task<ActionResult<List<Video>>> GetVideosByActor(string actorName)
    {
        var videos = await _databaseService.GetVideosByActor(actorName);
        return Ok(videos);
    }

    /// <summary>
    /// 获取所有演员列表
    /// </summary>
    [HttpGet("actors")]
    public async Task<ActionResult<List<string>>> GetAllActors()
    {
        var actors = await _databaseService.GetAllActors();
        return Ok(actors);
    }

    /// <summary>
    /// 按导演查询
    /// </summary>
    [HttpGet("videos/director/{director}")]
    public async Task<ActionResult<List<Video>>> GetVideosByDirector(string director)
    {
        var videos = await _databaseService.GetVideosByDirector(director);
        return Ok(videos);
    }

    /// <summary>
    /// 获取所有导演列表
    /// </summary>
    [HttpGet("directors")]
    public async Task<ActionResult<List<string>>> GetAllDirectors()
    {
        var directors = await _databaseService.GetAllDirectors();
        return Ok(directors);
    }

    /// <summary>
    /// 按分类查询
    /// </summary>
    [HttpGet("videos/genre/{genreName}")]
    public async Task<ActionResult<List<Video>>> GetVideosByGenre(string genreName)
    {
        var videos = await _databaseService.GetVideosByGenre(genreName);
        return Ok(videos);
    }

    /// <summary>
    /// 获取所有分类列表
    /// </summary>
    [HttpGet("genres")]
    public async Task<ActionResult<List<string>>> GetAllGenres()
    {
        var genres = await _databaseService.GetAllGenres();
        return Ok(genres);
    }

    /// <summary>
    /// 获取统计信息
    /// </summary>
    [HttpGet("stats")]
    public async Task<ActionResult<Dictionary<string, int>>> GetStats()
    {
        var stats = await _databaseService.GetStats();
        return Ok(stats);
    }

    /// <summary>
    /// 获取爬取任务列表
    /// </summary>
    [HttpGet("tasks")]
    public async Task<ActionResult<List<DatabaseService.CrawlTaskWithMagnets>>> GetCrawlTasks([FromQuery] int limit = 20)
    {
        var tasks = await _databaseService.GetCrawlTasks(limit);
        return Ok(tasks);
    }

    /// <summary>
    /// 获取所有去重的影片信息：导演、演员、发行商（单连接一次取齐）
    /// </summary>
    [HttpGet("metadata")]
    public async Task<ActionResult<MetadataResult>> GetMetadata()
    {
        var reference = await _databaseService.GetAllReferenceData();
        return Ok(new MetadataResult { Directors = reference.Directors, Actors = reference.Actors, Publishers = reference.Publishers });
    }

    public class MetadataResult
    {
        public List<string> Directors { get; set; } = new();
        public List<string> Actors { get; set; } = new();
        public List<string> Publishers { get; set; } = new();
    }

    /// <summary>
    /// 获取所有影片摘要（带24小时缓存）
    /// </summary>
    [HttpGet("videos/all")]
    public async Task<ActionResult<List<DatabaseService.VideoSummary>>> GetAllVideosCached()
    {
        var redis = HttpContext.RequestServices.GetRequiredService<RedisCacheService>();
        var db = HttpContext.RequestServices.GetRequiredService<DatabaseService>();

        // Try to get from cache
        var cached = redis.GetVideosCache();
        if (!string.IsNullOrEmpty(cached))
        {
            var cachedData = JsonSerializer.Deserialize<List<DatabaseService.VideoSummary>>(cached);
            if (cachedData != null)
            {
                return Ok(cachedData);
            }
        }

        // Cache miss - get from database
        var videos = await db.GetAllVideosSummary();
        var json = JsonSerializer.Serialize(videos);

        // Write to cache asynchronously (fire and forget)
        _ = redis.SetVideosCacheAsync(json);

        return Ok(videos);
    }

    /// <summary>
    /// 清除影片缓存
    /// </summary>
    [HttpPost("videos/clear-cache")]
    public ActionResult ClearVideosCache()
    {
        var redis = HttpContext.RequestServices.GetRequiredService<RedisCacheService>();
        redis.ClearVideosCache();
        return Ok(new { message = "Cache cleared" });
    }

    /// <summary>
    /// 按条件查询视频 (替代 61001 的 GetAvModelByWhere)
    /// </summary>
    [HttpGet("videos/query")]
    public async Task<ActionResult<List<Video>>> QueryVideos(
        [FromQuery] string? uuid,
        [FromQuery] string? avId,
        [FromQuery] string? url,
        [FromQuery] string? name)
    {
        var videos = await _databaseService.QueryVideos(uuid, avId, url, name);
        return Ok(videos);
    }

    /// <summary>
    /// 保存视频 (替代 61001 的 SaveAvModel)
    /// </summary>
    [HttpPost("videos")]
    public async Task<ActionResult<Video>> SaveVideo([FromBody] VideoSaveRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Url))
        {
            return BadRequest("Url is required");
        }

        var video = await _databaseService.SaveVideo(request);
        return Ok(video);
    }

    /// <summary>
    /// 保存 CommonModel (替代 61001 的 SaveCommonModel)
    /// </summary>
    [HttpPost("commonmodels")]
    public async Task<ActionResult<bool>> SaveCommonModels([FromBody] List<CommonModelRequest> models)
    {
        var result = await _databaseService.SaveCommonModels(models);
        return Ok(result);
    }
}