using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Cors;
using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Controllers;

[ApiController]
[Route("api/[controller]")]
[EnableCors]
public class TasksController : ControllerBase
{
    private readonly DatabaseService _databaseService;
    private readonly AvFileIndexService _avFiles;
    private readonly ILogger<TasksController> _logger;

    public TasksController(DatabaseService databaseService, AvFileIndexService avFiles, ILogger<TasksController> logger)
    {
        _databaseService = databaseService;
        _avFiles = avFiles;
        _logger = logger;
    }

    /// <summary>
    /// 获取分页任务列表
    /// </summary>
    [HttpGet("list")]
    public async Task<ActionResult> GetTaskList([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        var (tasks, totalCount) = await _databaseService.GetTaskList(page, pageSize);
        var totalPages = (int)Math.Ceiling((double)totalCount / pageSize);

        return Ok(new
        {
            page,
            pageSize,
            totalCount,
            totalPages,
            tasks
        });
    }

    /// <summary>
    /// 获取所有爬取任务
    /// </summary>
    [HttpGet]
    public async Task<ActionResult> GetTasks([FromQuery] int limit = 20)
    {
        var tasks = await _databaseService.GetCrawlTasks(limit);
        return Ok(tasks);
    }

    /// <summary>
    /// 获取指定任务详情
    /// </summary>
    [HttpGet("{taskId}")]
    public async Task<ActionResult> GetTask(int taskId)
    {
        var tasks = await _databaseService.GetCrawlTasks(100);
        var task = tasks.FirstOrDefault(t => t.Id == taskId);

        if (task == null)
        {
            return NotFound(new { message = $"Task {taskId} not found" });
        }

        return Ok(task);
    }

    /// <summary>
    /// 获取任务的实时日志（内存环形缓冲，见 CrawlTaskLog）
    /// </summary>
    [HttpGet("{taskId}/logs")]
    public ActionResult GetTaskLogs(int taskId)
    {
        return Ok(new
        {
            taskId,
            logs = CrawlTaskLog.Get(taskId)
        });
    }

    /// <summary>
    /// 获取任务详情（视频和磁力链接）
    /// </summary>
    [HttpGet("{taskId}/videos")]
    public async Task<ActionResult> GetTaskVideos(int taskId, [FromQuery] string? filter = null)
    {
        var videos = await _databaseService.GetTaskVideosWithMagnets(taskId);

        // 本地文件判断统一走 Redis avfiles 索引（source=everything）：
        // 同一番号可能有多条（不同路径/分集），取文件最大的那条作为展示信息。
        if (videos.Count > 0)
        {
            var codes = videos.Select(v => v.Code).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().ToList();
            var lookup = await _avFiles.LookupAsync(codes, AvFileSources.Everything);
            foreach (var video in videos)
            {
                var norm = FavoriteCode.Normalize(video.Code);
                if (norm.Length == 0 || !lookup.TryGetValue(norm, out var entries) || entries.Count == 0) continue;
                var largest = entries.OrderByDescending(e => e.FileSize).First();
                video.HasLocalFile = true;
                video.LocalFileSize = largest.FileSize;
                video.LocalFilePath = largest.Path;
            }
        }

        if (!string.IsNullOrEmpty(filter) && filter != "all")
        {
            if (filter == "local")
            {
                videos = videos.Where(v => v.HasLocalFile).ToList();
            }
            else if (filter == "remote")
            {
                videos = videos.Where(v => !v.HasLocalFile).ToList();
            }
        }

        return Ok(videos);
    }

    /// <summary>
    /// 删除任务。先取消进程内可能仍在跑的爬取循环——只删 DB 行不取消会让孤儿循环继续
    /// 占 fetcher 队列并持续产生 FK 23503（crawl_task_videos 引用已删的任务行）。
    /// </summary>
    [HttpPost("{taskId}/delete")]
    public async Task<ActionResult> DeleteTask(int taskId)
    {
        CrawlCancellationService.Cancel(taskId);
        await _databaseService.DeleteTask(taskId);
        return Ok(new { message = "Task deleted" });
    }

    /// <summary>
    /// 删除任务 (DELETE method)
    /// </summary>
    [HttpDelete("{taskId}")]
    public async Task<ActionResult> DeleteTask2(int taskId)
    {
        CrawlCancellationService.Cancel(taskId);
        await _databaseService.DeleteTask(taskId);
        return Ok(new { message = "Task deleted" });
    }

    /// <summary>
    /// 批量删除任务
    /// </summary>
    [HttpPost("batch-delete")]
    public async Task<ActionResult> BatchDeleteTasks([FromBody] BatchDeleteRequest request)
    {
        if (request?.Ids == null || request.Ids.Count == 0)
        {
            return BadRequest(new { error = "ids is required" });
        }

        // 先逐个取消进程内爬取循环，避免删行后孤儿循环占队 + FK 23503（见 DeleteTask 注释）
        foreach (var id in request.Ids)
        {
            CrawlCancellationService.Cancel(id);
        }
        await _databaseService.DeleteTasks(request.Ids);
        return Ok(new { message = $"Deleted {request.Ids.Count} tasks" });
    }

    public class BatchDeleteRequest
    {
        public List<int> Ids { get; set; } = new();
    }

    /// <summary>
    /// 手动触发爬取任务 (JavLibrary)
    /// </summary>
    [HttpPost("crawl")]
    public async Task<ActionResult> TriggerCrawl([FromQuery] int pages = 20, [FromQuery] bool searchMagnets = true)
    {
        var crawlService = HttpContext.RequestServices.GetRequiredService<CrawlService>();
        var result = await crawlService.RunCrawlAsync(pages, searchMagnets);

        if (result.Status == "completed")
        {
            return Ok(new
            {
                result.TaskId,
                result.TaskName,
                result.Source,
                result.Pages,
                result.VideosUpdated,
                result.VideosWithMagnets,
                result.TotalMagnets,
                result.Status,
                message = $"Crawled {pages} pages, found {result.VideosUpdated} videos"
            });
        }
        else
        {
            return BadRequest(new
            {
                result.TaskId,
                result.TaskName,
                result.Source,
                result.Status,
                error = "Crawl task failed"
            });
        }
    }

    /// <summary>
    /// 手动触发爬取任务 (JavBus)
    /// </summary>
    [HttpPost("crawl/javbus")]
    public async Task<ActionResult> TriggerJavBusCrawl([FromQuery] int pages = 20, [FromQuery] bool searchMagnets = true)
    {
        var crawlService = HttpContext.RequestServices.GetRequiredService<CrawlService>();
        var result = await crawlService.RunJavBusCrawlAsync(pages, searchMagnets);

        if (result.Status == "completed")
        {
            return Ok(new
            {
                result.TaskId,
                result.TaskName,
                result.Source,
                result.Pages,
                result.VideosUpdated,
                result.VideosWithMagnets,
                result.TotalMagnets,
                result.Status,
                message = $"Crawled JavBus {pages} pages, found {result.VideosUpdated} videos"
            });
        }
        else
        {
            return BadRequest(new
            {
                result.TaskId,
                result.TaskName,
                result.Source,
                result.Status,
                error = "JavBus crawl task failed"
            });
        }
    }

    /// <summary>
    /// 发起爬取任务（异步执行）
    /// </summary>
    [HttpPost("crawl/start")]
    public async Task<ActionResult> StartCrawl([FromBody] Models.CrawlRequest request)
    {
        _logger.LogInformation("StartCrawl called: source={Source}, pages={Pages}", request.Source, request.Pages);

        // 完全放开并发：多个 javlibrary / javbus 任务可同时运行，互不阻挡。
        // 每个任务有独立 task 行 + 独立 cancellation token，CrawlService 无共享可变状态，可安全并发。

        var startTime = DateTime.Now;
        var taskName = $"{request.Source.ToUpper()}_{startTime:yyyyMMdd_HHmmss}";

        // 先建任务行，拿到 taskId 后再注册 cancellation token，这样 stop endpoint 能精确投递
        var taskId = await _databaseService.CreateCrawlTask(taskName, request.Source);

        var crawlService = HttpContext.RequestServices.GetRequiredService<CrawlService>();

        // 触发爬取（异步执行，不等待完成）
        _ = Task.Run(async () =>
        {
            var ct = CrawlCancellationService.Register(taskId);
            try
            {
                if (request.Source.ToLower() == "javbus")
                {
                    await crawlService.RunJavBusCrawlAsync(request.Pages, true, ct, taskId);
                }
                else
                {
                    await crawlService.RunCrawlAsync(request.Pages, true, ct, taskId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Crawl failed for source {Source}", request.Source);
            }
            finally
            {
                CrawlCancellationService.Unregister(taskId);
            }
        });

        return Ok(new { taskId, taskName, message = "任务已创建" });
    }

    /// <summary>
    /// 粘贴的 JavLibrary / JavBus URL 发起任务（异步执行）。每项可为详情页或列表页：
    /// 详情页抓当前 AV；列表页跟随站点下一页链接，maxPages 为空翻到末页，有值则限制最高页数。
    /// 非目标域名/非法 URL 在创建前跳过；单个链接失败只记录并继续，不影响整个任务。
    /// </summary>
    [HttpPost("crawl/tabs")]
    public async Task<ActionResult> StartTabsCrawl([FromBody] Models.TabsCrawlRequest request)
    {
        if (request?.Items == null || request.Items.Count == 0)
        {
            return BadRequest(new { error = "items 不能为空" });
        }
        if (request.MaxPages.HasValue && (request.MaxPages.Value < 1 || request.MaxPages.Value > 2000))
        {
            return BadRequest(new { error = "列表最高抓取页数必须在 1–2000 之间；留空表示翻完所有页" });
        }

        // 只保留严格的 javlibrary.com / javbus.com URL；无效项静默跳过并去重。
        var items = new List<Models.TabItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in request.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Url)) continue;
            if (!CrawlUrlHelper.TryClassifySource(item.Url, out var source, out _)) continue;
            var normalized = CrawlUrlHelper.NormalizeAbsoluteUrl(item.Url);
            if (normalized.Length == 0) continue;
            var dedupeKey = normalized.TrimEnd('/');
            if (!seen.Add(dedupeKey)) continue;

            items.Add(new Models.TabItem { Source = source, Url = normalized });
        }

        if (items.Count == 0)
        {
            return BadRequest(new { error = "没有有效的 javlibrary.com / javbus.com 链接；其他链接已跳过" });
        }

        _logger.LogInformation("StartTabsCrawl called: {Count} items, maxPages={MaxPages}", items.Count, request.MaxPages);
        return await LaunchTabsTaskAsync(items, request.MaxPages, allowListPages: true);
    }

    /// <summary>
    /// 一键从「当前 Chrome 打开的标签页」发起按番号抓取（异步执行）。
    /// 由服务端进程运行 osascript 枚举 Chrome 标签 URL，再复用 /crawl/tabs 的任务创建逻辑。
    /// 需要一次 macOS 自动化授权：系统设置→隐私与安全性→自动化→允许本服务控制 Google Chrome。
    /// </summary>
    [HttpPost("crawl/tabs/from-chrome")]
    public async Task<ActionResult> StartTabsFromChrome()
    {
        var urls = await ReadChromeTabs();
        if (urls == null || urls.Count == 0)
        {
            return BadRequest(new
            {
                error = "读取 Chrome 标签页失败：请前往「系统设置 → 隐私与安全性 → 自动化」，允许本服务控制 Google Chrome；或用下方粘贴 URL 兜底。"
            });
        }

        var items = new List<Models.TabItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in urls)
        {
            if (!CrawlUrlHelper.TryClassifySource(raw, out var source, out _)) continue;
            var url = CrawlUrlHelper.NormalizeAbsoluteUrl(raw);
            if (url.Length == 0 || !seen.Add(url.TrimEnd('/'))) continue;
            items.Add(new Models.TabItem { Source = source, Url = url });
        }

        if (items.Count == 0)
        {
            return BadRequest(new { error = "当前 Chrome 中没有 javlibrary / javbus 的标签页" });
        }

        _logger.LogInformation("StartTabsFromChrome found {Count} items", items.Count);
        // Chrome 标签导入保持旧语义：仅处理详情页，避免把首页/演员列表页误展开成全量任务。
        return await LaunchTabsTaskAsync(items, maxPages: null, allowListPages: false);
    }

    /// <summary>枚举 Google Chrome 全部标签 URL；无法访问（未授权/超时）时返回 null。</summary>
    private async Task<List<string>?> ReadChromeTabs()
    {
        const string script =
            "tell application \"Google Chrome\"\n" +
            "set output to \"\"\n" +
            "repeat with w in windows\n" +
            "    repeat with t in tabs of w\n" +
            "        set output to output & (URL of t) & linefeed\n" +
            "    end repeat\n" +
            "end repeat\n" +
            "return output\n" +
            "end tell";

        try
        {
            var psi = new ProcessStartInfo("osascript")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(script);

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
                return null;
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            _logger.LogInformation("osascript exit={ExitCode}, stderr={Stderr}", proc.ExitCode, stderr);

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return null;
            return stdout.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "osascript failed");
            return null;
        }
    }

    /// <summary>按 items 列表创建 TABS 任务并异步执行（粘贴 URL / Chrome 标签共用）。</summary>
    private async Task<ActionResult> LaunchTabsTaskAsync(List<Models.TabItem> items, int? maxPages, bool allowListPages)
    {
        var startTime = DateTime.Now;
        var taskName = $"TABS_{startTime:yyyyMMdd_HHmmss}";

        // 先建任务行，拿到 taskId 后再注册 cancellation token，这样 stop endpoint 能精确投递
        var taskId = await _databaseService.CreateCrawlTask(taskName, "tabs");

        var crawlService = HttpContext.RequestServices.GetRequiredService<CrawlService>();

        // 触发抓取（异步执行，不等待完成）
        _ = Task.Run(async () =>
        {
            var ct = CrawlCancellationService.Register(taskId);
            try
            {
                await crawlService.RunTabsCrawlAsync(items, ct, taskId, maxPages, allowListPages);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Tabs crawl failed: {TaskName}", taskName);
            }
            finally
            {
                CrawlCancellationService.Unregister(taskId);
            }
        });

        return Ok(new { taskId, taskName, maxPages, allowListPages, message = "任务已创建" });
    }

    /// <summary>
    /// 停止正在运行的爬取任务。后台会在下一个取消检查点（页/视频边界）抛出并把 status 写为 stopped。
    /// 进程内没有活跃 token 但 DB 里仍标记 running 的，是上次异常退出/重启遗留的「卡住」任务，
    /// 直接在 DB 里置为 stopped，避免任务列表永远显示「运行中」且停止无效。
    /// </summary>
    [HttpPost("{taskId}/stop")]
    public async Task<ActionResult> StopTask(int taskId)
    {
        if (CrawlCancellationService.Cancel(taskId))
        {
            return Ok(new { message = "停止信号已发送" });
        }

        var status = await _databaseService.GetCrawlTaskStatus(taskId);
        if (status == "running")
        {
            await _databaseService.EndCrawlTask(taskId, "stopped");
            return Ok(new { message = "任务已标记为停止（进程内无活跃运行）" });
        }

        return NotFound(new { error = "任务未在运行或已完成" });
    }

    /// <summary>
    /// 修复所有卡住的任务状态
    /// </summary>
    [HttpPost("fix-stuck-tasks")]
    public async Task<ActionResult> FixStuckTasks()
    {
        var affected = await _databaseService.FixStuckTasks();
        return Ok(new { message = $"已修复 {affected} 个任务" });
    }
}
