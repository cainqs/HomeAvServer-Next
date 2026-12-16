using System.Text.Json;
using System.Text.RegularExpressions;

namespace FileRenameTool;

/// <summary>
/// 文件重命名工具
/// 递归遍历文件夹中大于500MB的视频文件，调用API匹配后移动到Rename文件夹
/// </summary>
class Program
{
    private static readonly string[] VideoExtensions =
    {
        ".mp4", ".avi", ".mkv", ".mov", ".wmv", ".flv", ".webm", ".m4v",
        ".mpg", ".mpeg", ".ts", ".mts", ".m2ts", ".vob", ".rmvb", ".3gp", ".3g2", ".f4v"
    };

    private const long FileSizeThreshold = 500 * 1024 * 1024; // 500MB

    static async Task<int> Main(string[] args)
    {
        // 处理发布命令
        if (args.Length > 0 && args[0] == "publish")
        {
            return await PublishWinX64(args);
        }

        if (args.Length < 2)
        {
            Console.WriteLine("用法: FileRenameTool <文件夹路径> <移动目标目录> [--api <API地址>]");
            Console.WriteLine("示例: FileRenameTool /path/to/videos /path/to/output");
            Console.WriteLine("       FileRenameTool /path/to/videos /path/to/output --api http://localhost:9091");
            Console.WriteLine();
            Console.WriteLine("发布命令: FileRenameTool publish [目标目录]");
            Console.WriteLine("         默认目标: 由 PUBLISH_TARGET 环境变量指定");
            return 1;
        }

        var folderPath = args[0];
        var moveToFolder = args[1];
        var apiBaseUrl = "http://localhost:9091";

        // 解析参数
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--api" && i + 1 < args.Length)
            {
                apiBaseUrl = args[i + 1];
                i++;
            }
        }

        if (!Directory.Exists(folderPath))
        {
            Console.WriteLine($"错误: 文件夹不存在: {folderPath}");
            return 1;
        }

        if (!Directory.Exists(moveToFolder))
        {
            Directory.CreateDirectory(moveToFolder);
            Console.WriteLine($"创建目标文件夹: {moveToFolder}");
        }

        Console.WriteLine($"扫描文件夹: {folderPath}");
        Console.WriteLine($"移动目标: {moveToFolder}");
        Console.WriteLine($"API地址: {apiBaseUrl}");
        Console.WriteLine();

        // 查找所有大于500MB的视频文件
        var videoFiles = FindLargeVideoFiles(folderPath);
        Console.WriteLine($"找到 {videoFiles.Count} 个大于500MB的视频文件");
        Console.WriteLine();

        if (videoFiles.Count == 0)
        {
            Console.WriteLine("没有找到符合条件的视频文件");
            return 0;
        }

        // 使用HttpClient
        using var httpClient = new HttpClient();
        httpClient.Timeout = TimeSpan.FromSeconds(30);

        int successCount = 0;
        int failedCount = 0;

        // 处理每个文件
        foreach (var file in videoFiles)
        {
            Console.Write($"处理: {Path.GetFileName(file)} ... ");

            try
            {
                // 调用API搜索文件
                var encodedPath = Uri.EscapeDataString(file);
                var url = $"{apiBaseUrl}/api/rename/searchfile?filePath={encodedPath}";

                var response = await httpClient.GetAsync(url);

                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"API调用失败: {response.StatusCode}");
                    failedCount++;
                    continue;
                }

                var json = await response.Content.ReadAsStringAsync();
                var result = JsonSerializer.Deserialize<RenameResult>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (result == null)
                {
                    Console.WriteLine("API返回为空");
                    failedCount++;
                    continue;
                }

                if (!result.IsSuccess)
                {
                    Console.WriteLine($"匹配失败: {result.Error ?? "未知错误"}");
                    failedCount++;
                    continue;
                }

                // 获取新文件名
                var newFileName = result.NewPath != null ? Path.GetFileName(result.NewPath) : null;
                if (string.IsNullOrEmpty(newFileName))
                {
                    Console.WriteLine("无法获取新文件名");
                    failedCount++;
                    continue;
                }

                // 处理文件名冲突
                var targetPath = Path.Combine(moveToFolder, newFileName);
                if (File.Exists(targetPath))
                {
                    var baseName = Path.GetFileNameWithoutExtension(newFileName);
                    var ext = Path.GetExtension(newFileName);
                    int counter = 1;
                    while (File.Exists(targetPath))
                    {
                        newFileName = $"{baseName}_{counter}{ext}";
                        targetPath = Path.Combine(moveToFolder, newFileName);
                        counter++;
                    }
                }

                // 移动文件
                File.Move(file, targetPath);
                Console.WriteLine($"成功 -> {newFileName}");
                successCount++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"错误: {ex.Message}");
                failedCount++;
            }
        }

        Console.WriteLine();
        Console.WriteLine("========== 处理完成 ==========");
        Console.WriteLine($"总数: {videoFiles.Count}");
        Console.WriteLine($"成功: {successCount}");
        Console.WriteLine($"失败: {failedCount}");
        Console.WriteLine($"输出目录: {moveToFolder}");

        return 0;
    }

    /// <summary>
    /// 递归查找大于500MB的视频文件
    /// </summary>
    private static List<string> FindLargeVideoFiles(string folderPath)
    {
        var result = new List<string>();

        try
        {
            foreach (var file in Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories))
            {
                try
                {
                    var extension = Path.GetExtension(file).ToLower();
                    if (!VideoExtensions.Contains(extension))
                        continue;

                    var fileInfo = new FileInfo(file);
                    if (fileInfo.Length > FileSizeThreshold)
                    {
                        result.Add(file);
                    }
                }
                catch
                {
                    // 跳过无法访问的文件
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"扫描文件夹时出错: {ex.Message}");
        }

        return result;
    }

    /// <summary>
    /// 发布 win-x64 版本到指定目录
    /// </summary>
    private static async Task<int> PublishWinX64(string[] args)
    {
        var defaultTarget = Environment.GetEnvironmentVariable("PUBLISH_TARGET") ?? "";
        var targetFolder = args.Length > 1 ? args[1] : defaultTarget;

        if (string.IsNullOrEmpty(targetFolder))
        {
            Console.WriteLine("用法: FileRenameTool publish <目标目录>  或设置 PUBLISH_TARGET 环境变量");
            return 1;
        }

        Console.WriteLine("=== 发布 win-x64 版本 ===");
        Console.WriteLine($"目标目录: {targetFolder}");
        Console.WriteLine();

        // 创建目标目录（如果不存在）
        if (!Directory.Exists(targetFolder))
        {
            try
            {
                Directory.CreateDirectory(targetFolder);
                Console.WriteLine($"创建目标目录: {targetFolder}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"创建目标目录失败: {ex.Message}");
                return 1;
            }
        }

        // 获取项目根目录
        var projectDir = AppContext.BaseDirectory;
        // 从 bin/Debug/net8.0 或 bin/Release/net8.0 往上找
        while (projectDir != null && !File.Exists(Path.Combine(projectDir, "FileRenameTool.csproj")))
        {
            projectDir = Directory.GetParent(projectDir)?.FullName;
        }

        if (projectDir == null)
        {
            Console.WriteLine("找不到项目根目录");
            return 1;
        }

        var publishDir = Path.Combine(projectDir, "publish", "win-x64");

        Console.WriteLine($"项目目录: {projectDir}");
        Console.WriteLine($"发布目录: {publishDir}");
        Console.WriteLine();

        // 执行 dotnet publish
        Console.WriteLine("执行 dotnet publish -c Release -r win-x64 --self-contained...");
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"publish \"{Path.Combine(projectDir, "FileRenameTool.csproj")}\" -c Release -r win-x64 --self-contained -o \"{publishDir}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = System.Diagnostics.Process.Start(startInfo);
        if (process == null)
        {
            Console.WriteLine("启动 dotnet 命令失败");
            return 1;
        }

        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
        {
            Console.WriteLine($"发布失败: {error}");
            return 1;
        }

        Console.WriteLine("发布成功!");
        Console.WriteLine();

        // 复制到目标目录
        Console.WriteLine($"复制文件到 {targetFolder}...");

        var publishDirInfo = new DirectoryInfo(publishDir);
        var filesCopied = 0;

        foreach (var file in publishDirInfo.GetFiles("*", SearchOption.AllDirectories))
        {
            var relativePath = file.FullName.Substring(publishDir.Length + 1);
            var targetPath = Path.Combine(targetFolder, relativePath);

            var targetDir = Path.GetDirectoryName(targetPath);
            if (targetDir != null && !Directory.Exists(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }

            File.Copy(file.FullName, targetPath, true);
            filesCopied++;
        }

        Console.WriteLine($"复制完成: {filesCopied} 个文件");
        Console.WriteLine();
        Console.WriteLine($"=== 发布完成 ===");
        Console.WriteLine($"输出目录: {targetFolder}");

        return 0;
    }
}

/// <summary>
/// API返回的重命名结果
/// </summary>
public class RenameResult
{
    public string OriginalPath { get; set; } = "";
    public string? NewPath { get; set; }
    public string? MatchedCode { get; set; }
    public bool HasSubtitle { get; set; }
    public string? Error { get; set; }
    public bool IsSuccess { get; set; }
}