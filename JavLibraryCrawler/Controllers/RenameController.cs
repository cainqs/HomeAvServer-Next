using Microsoft.AspNetCore.Mvc;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
public class RenameController : ControllerBase
{
    private readonly FileRenameService _renameService;
    private readonly ILogger<RenameController> _logger;

    public RenameController(FileRenameService renameService, ILogger<RenameController> logger)
    {
        _renameService = renameService;
        _logger = logger;
    }

    /// <summary>
    /// 批量生成新文件名
    /// </summary>
    [HttpPost("generate")]
    public async Task<ActionResult> GenerateNewFileName([FromForm] List<string> filePaths)
    {
        if (filePaths == null || filePaths.Count == 0)
        {
            return BadRequest(new { error = "请提供文件路径列表" });
        }

        var results = await _renameService.BatchRename(filePaths);

        return Ok(new
        {
            total = results.Count,
            success = results.Count(r => r.IsSuccess),
            failed = results.Count(r => !r.IsSuccess),
            results = results.Select(r => new
            {
                originalPath = r.OriginalPath,
                newPath = r.NewPath,
                matchedCode = r.MatchedCode,
                hasSubtitle = r.HasSubtitle,
                error = r.Error,
                isSuccess = r.IsSuccess
            })
        });
    }

    /// <summary>
    /// 根据文件名搜索匹配的影片信息
    /// </summary>
    [HttpGet("searchfile")]
    public async Task<ActionResult> TestGenerate(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return BadRequest(new { error = "请提供文件路径" });
        }

        var result = await _renameService.GenerateNewFileName(filePath);

        return Ok(new
        {
            originalPath = result.OriginalPath,
            newPath = result.NewPath,
            matchedCode = result.MatchedCode,
            hasSubtitle = result.HasSubtitle,
            error = result.Error,
            isSuccess = result.IsSuccess
        });
    }
}