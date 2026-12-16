using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PlayHistoryController : ControllerBase
{
    private readonly DatabaseService _databaseService;
    private readonly ILogger<PlayHistoryController> _logger;

    public PlayHistoryController(DatabaseService databaseService, ILogger<PlayHistoryController> logger)
    {
        _databaseService = databaseService;
        _logger = logger;
    }

    /// <summary>
    /// 保存播放记录，重复插入播放次数+1
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<int>> SavePlayHistory([FromBody] PlayHistoryRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FileName))
        {
            return BadRequest("FileName is required");
        }

        // 提取文件名部分（去掉路径）
        var fileName = Path.GetFileName(request.FileName);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return BadRequest("Invalid file name");
        }

        var playCount = await _databaseService.IncrementPlayCount(fileName);
        return Ok(playCount);
    }

    /// <summary>
    /// 查询播放记录
    /// </summary>
    [HttpGet("{fileName}")]
    public async Task<ActionResult<int>> GetPlayHistory(string fileName)
    {
        // 提取文件名部分（去掉路径）
        var pureFileName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(pureFileName))
        {
            return Ok(0);
        }

        var playCount = await _databaseService.GetPlayCount(pureFileName);
        return Ok(playCount);
    }

    /// <summary>
    /// 标记单个文件为未播放
    /// </summary>
    [HttpDelete("{file}")]
    public async Task<ActionResult<bool>> ResetPlayHistory(string file)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            return BadRequest("File name is required");
        }

        var fileName = Path.GetFileName(file);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return BadRequest("Invalid file name");
        }

        var success = await _databaseService.ResetPlayCount(fileName);
        return Ok(success);
    }

    /// <summary>
    /// 批量标记文件为未播放
    /// </summary>
    [HttpDelete]
    public async Task<ActionResult<bool>> ResetPlayHistoryBatch([FromBody] List<string> files)
    {
        if (files == null || files.Count == 0)
        {
            return Ok(true);
        }

        // 提取文件名部分（去掉路径）
        var fileNames = files.Select(f => Path.GetFileName(f)).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
        if (fileNames.Count == 0)
        {
            return BadRequest("No valid file names provided");
        }

        var success = await _databaseService.ResetPlayCountBatch(fileNames);
        return Ok(success);
    }
}

public class PlayHistoryRequest
{
    public string FileName { get; set; } = "";
}
