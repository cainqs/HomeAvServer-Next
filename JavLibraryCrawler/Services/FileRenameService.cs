using System.Text;
using System.Text.RegularExpressions;
using JavLibraryCrawler.Models;

namespace JavLibraryCrawler.Services;

/// <summary>
/// 文件重命名服务
/// </summary>
public class FileRenameService
{
    private readonly DatabaseService _databaseService;
    private readonly ILogger<FileRenameService> _logger;

    public FileRenameService(DatabaseService databaseService, ILogger<FileRenameService> logger)
    {
        _databaseService = databaseService;
        _logger = logger;
    }

    /// <summary>
    /// 根据文件名匹配影片，生成新的文件名
    /// 格式: 番号-影片名称-有字幕加c.后缀
    /// 例如: ABC-123-电影名称-c.mp4
    /// </summary>
    public async Task<RenameResult> GenerateNewFileName(string filePath)
    {
        var result = new RenameResult { OriginalPath = filePath };

        try
        {
            var rawFileName = Path.GetFileNameWithoutExtension(filePath);
            var extension = Path.GetExtension(filePath).ToLower();

            // 应用已记录的固定文件名替换模式（由小模型识别并落库）
            var fileName = await RenamePatternStore.ApplyPatternsAsync(rawFileName);

            // 从文件名提取番号
            var code = ExtractCodeFromFileName(fileName);
            if (string.IsNullOrEmpty(code) && SmallModelSetting.Enabled)
            {
                var hint = await SmallModelAnalyzer.AnalyzeFileNameAsync(fileName);
                if (hint != null)
                {
                    if (hint.Kind == "code" && !string.IsNullOrEmpty(hint.Code))
                    {
                        code = hint.Code.ToUpperInvariant();
                        _logger.LogInformation("小模型识别番号 {Code}（{File}）置信度 {Conf:0.00}：{Reason}", code, rawFileName, hint.Confidence, hint.Reason);
                    }
                    else if (!string.IsNullOrEmpty(hint.Pattern))
                    {
                        await RenamePatternStore.SavePatternAsync(hint.Pattern, hint.Replacement, hint.IsRegex, hint.Reason);
                        var p = new RenamePattern { Pattern = hint.Pattern, Replacement = hint.Replacement, IsRegex = hint.IsRegex };
                        var adjusted = RenamePatternStore.ApplyPattern(fileName, p);
                        code = ExtractCodeFromFileName(adjusted);
                        if (!string.IsNullOrEmpty(code)) fileName = adjusted;
                        _logger.LogInformation("小模型记录文件名替换模式 {Pattern} → {Replacement}（{File}）", hint.Pattern, hint.Replacement, rawFileName);
                    }
                }
            }
            if (string.IsNullOrEmpty(code))
            {
                result.Error = "无法从文件名提取番号";
                return result;
            }

            // 从数据库查询影片信息
            var videos = await _databaseService.SearchByCode(code);
            if (videos == null || videos.Count == 0)
            {
                result.Error = $"数据库中未找到番号: {code}";
                return result;
            }

            var video = videos.First();

            // 检查文件名是否包含中文字幕标识
            var hasSubtitle = rawFileName.Contains("-C.", StringComparison.OrdinalIgnoreCase) ||
                              rawFileName.Contains("-C ", StringComparison.OrdinalIgnoreCase) ||
                              rawFileName.Contains("[中文字幕]", StringComparison.OrdinalIgnoreCase) ||
                              rawFileName.Contains("字幕", StringComparison.OrdinalIgnoreCase);

            // 生成新文件名
            var newFileName = GenerateFileName(video.Code, video.Title, hasSubtitle, extension);

            // 获取新文件路径
            var directory = Path.GetDirectoryName(filePath) ?? "";
            result.NewPath = Path.Combine(directory, newFileName);
            result.MatchedCode = code;
            result.HasSubtitle = hasSubtitle;

            _logger.LogInformation("Generated new filename: {Old} -> {New}", fileName, newFileName);
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            _logger.LogError(ex, "Error generating new filename for {FilePath}", filePath);
        }

        return result;
    }

    /// <summary>
    /// 批量处理文件
    /// </summary>
    public async Task<List<RenameResult>> BatchRename(List<string> filePaths)
    {
        var results = new List<RenameResult>();

        foreach (var path in filePaths)
        {
            var result = await GenerateNewFileName(path);
            results.Add(result);
        }

        return results;
    }

    /// <summary>
    /// 从文件名提取番号
    /// 格式: 2-6位英文字母 + 连字符 + 3-5位数字
    /// </summary>
    private string? ExtractCodeFromFileName(string fileName)
    {
        // 直接在文件名中搜索番号格式，不做预处理避免破坏番号
        var match = Regex.Match(fileName, @"[A-Za-z]{2,6}-\d{3,5}", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            return match.Value.ToUpperInvariant();
        }

        return null;
    }

    /// <summary>
    /// 生成新文件名
    /// 格式: 番号-影片名称-有字幕加c.后缀
    /// </summary>
    private string GenerateFileName(string code, string title, bool hasSubtitle, string extension)
    {
        // 清理影片名称中的非法字符
        var cleanTitle = CleanFileName(title);

        // title 经常已经以番号开头（DB/JavLibrary/JavBus 的标题如 "ADN-799 朝、..."），
        // 直接拼会变成 "ADN-799-ADN-799 朝、..." 重号 → 先剥掉开头的番号段。
        if (!string.IsNullOrEmpty(cleanTitle) &&
            cleanTitle.StartsWith(code, StringComparison.OrdinalIgnoreCase))
        {
            cleanTitle = cleanTitle.Substring(code.Length).TrimStart(' ', '-', '　', ':', '：', '_');
        }

        // 构建新文件名
        var sb = new StringBuilder();
        sb.Append(code.ToUpper());

        if (!string.IsNullOrEmpty(cleanTitle))
        {
            sb.Append("-");
            sb.Append(cleanTitle);
        }

        if (hasSubtitle)
        {
            sb.Append("-c");
        }

        sb.Append(extension);

        return sb.ToString();
    }

    /// <summary>
    /// 清理文件名中的非法字符
    /// </summary>
    private string CleanFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return "";

        // Windows 文件名非法字符
        var invalidChars = new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
        var cleanName = fileName;

        foreach (var c in invalidChars)
        {
            cleanName = cleanName.Replace(c, '_');
        }

        // 移除多余的空格和横线
        cleanName = Regex.Replace(cleanName, @"\s+", " ");
        cleanName = Regex.Replace(cleanName, @"-+", "-");
        cleanName = cleanName.Trim(' ', '-');

        // 限制长度（Windows MAX_PATH 限制）
        if (cleanName.Length > 100)
        {
            cleanName = cleanName.Substring(0, 100);
        }

        return cleanName;
    }
}

/// <summary>
/// 重命名结果
/// </summary>
public class RenameResult
{
    /// <summary>
    /// 原文件路径
    /// </summary>
    public string OriginalPath { get; set; } = "";

    /// <summary>
    /// 新文件路径
    /// </summary>
    public string? NewPath { get; set; }

    /// <summary>
    /// 匹配的番号
    /// </summary>
    public string? MatchedCode { get; set; }

    /// <summary>
    /// 是否有字幕
    /// </summary>
    public bool HasSubtitle { get; set; }

    /// <summary>
    /// 错误信息
    /// </summary>
    public string? Error { get; set; }

    /// <summary>
    /// 是否成功
    /// </summary>
    public bool IsSuccess => !string.IsNullOrEmpty(NewPath) && string.IsNullOrEmpty(Error);
}