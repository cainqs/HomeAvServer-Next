namespace JavLibraryCrawler.Services;

public class CrawlBackgroundService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<CrawlBackgroundService> _logger;

    // 定时时刻（北京时间）来自 CrawlerSetting.CrawlHours（默认 6/18，每天两次），配置页可改并可启停。
    /// <summary>配置变更时唤醒循环，立即重算下一次触发时间。</summary>
    public static readonly SemaphoreSlim WakeSignal = new(0, int.MaxValue);

    public CrawlBackgroundService(IServiceProvider serviceProvider, ILogger<CrawlBackgroundService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Crawl background service started, scheduled at Beijing time 6:00 / 18:00 daily");

        // 进程重启：上一进程未完成的 running 任务无法续跑 → 启动即标为 stopped（终止）。
        // DB 可能刚就绪，短暂重试几次，避免一次连不上就漏标。
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var dbService = scope.ServiceProvider.GetRequiredService<DatabaseService>();
                var fixedCount = await dbService.FixStuckTasks();
                if (fixedCount > 0)
                    _logger.LogInformation("Startup: marked {Count} unfinished crawl task(s) as stopped", fixedCount);
                break;
            }
            catch (Exception ex)
            {
                if (attempt == 4)
                    _logger.LogWarning(ex, "Startup FixStuckTasks failed after retries");
                else
                    await Task.Delay(2000, stoppingToken);
            }
        }

        // 只在每天北京时间 6:00 / 18:00 触发；启动/重新部署不再立即触发第一轮。
        // 完全放开并发：定时任务不因手动任务或其他任务在跑而跳过，多个爬取可同时运行。
        // 每轮整体 try/catch：任意一瞬的异常（含下方 FixStuckTasks 的 DB 抖动）只跳过本轮并记日志，
        // 绝不把整个定时循环弄死——否则一次断连会让后续所有槽位永久失效（2026-11 线上事故根因）。
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!CrawlerSetting.CrawlEnabled)
                {
                    // 已禁用：等待唤醒或 1 分钟后再检查（配置页改开关可很快生效）
                    await Task.WhenAny(Task.Delay(TimeSpan.FromMinutes(1), stoppingToken), WakeSignal.WaitAsync(stoppingToken));
                    continue;
                }

                var delay = DelayUntilNextSchedule();
                _logger.LogInformation("Next scheduled crawl in {Delay}", delay);

                var delayTask = Task.Delay(delay, stoppingToken);
                var wakeTask = WakeSignal.WaitAsync(stoppingToken);
                var finished = await Task.WhenAny(delayTask, wakeTask);
                if (finished == wakeTask) continue; // 配置变更唤醒 → 重新计算
                await delayTask;
                if (!CrawlerSetting.CrawlEnabled) continue;

                await RunScheduledCrawlAsync();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // 正常停机
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Scheduled crawl iteration failed, will retry at next scheduled time");
            }
        }
    }

    /// <summary>
    /// 执行一轮定时爬取：先清理上次异常退出遗留的「卡住」任务，再以 javlibrary 为 seed 抓更新列表、
    /// 每个番号对其余来源互查，之后再以 javbus 为 seed 抓 javbus 自己的更新列表。
    /// 抛出的异常由 ExecuteAsync 的统一 catch 兜底（单轮失败不阻断后续槽位）。
    /// </summary>
    private async Task RunScheduledCrawlAsync()
    {
        // 进程内没有活跃爬取（token 表为空）时才清理上次异常退出遗留的「卡住」任务，
        // 避免放开并发后把正在运行的真实任务误标为 completed。
        if (!CrawlCancellationService.HasActive)
        {
            using var checkScope = _serviceProvider.CreateScope();
            var dbService = checkScope.ServiceProvider.GetRequiredService<DatabaseService>();
            var fixedCount = await dbService.FixStuckTasks();
            if (fixedCount > 0)
            {
                _logger.LogInformation("Fixed {Count} stuck crawl task(s)", fixedCount);
            }
        }

        using var scope = _serviceProvider.CreateScope();
        var crawlService = scope.ServiceProvider.GetRequiredService<CrawlService>();

        _logger.LogInformation("Running scheduled crawl");

        // JavLibrary: 以 javlibrary 为 seed 抓更新列表，每个番号再对其余启用来源互查。
        // 页数按 Crawler:PageBudgets 预算（默认 javlibrary=20）。某来源失败/空不阻断其余。
        var result = await crawlService.RunCrawlAsync(crawlService.GetPageBudget("javlibrary"), true);
        if (result.Status == "stopped")
        {
            // 用户停止了本槽的 JavLibrary 部分：不再继续启动 JavBus，避免「点了停止还在爬」的错觉
            _logger.LogInformation("Scheduled JavLibrary crawl stopped by user, skipping JavBus");
            return;
        }

        // JavBus: 单独以其为 seed 抓 javbus 自己的更新列表（页数为 PageBudgets 预算，默认 javbus=10）。
        await crawlService.RunJavBusCrawlAsync(crawlService.GetPageBudget("javbus"), true);

        _logger.LogInformation("Scheduled crawl completed");
    }

    /// <summary>
    /// 计算距离下一次调度时刻（北京时间 6:00 / 18:00）的等待时长。
    /// 北京时间 = UTC+8 且无夏令时，直接用固定偏移做算术，不依赖系统时区数据库。
    /// </summary>
    private static TimeSpan DelayUntilNextSchedule()
    {
        var beijing = DateTime.UtcNow.AddHours(8); // 北京墙上时间
        var today = beijing.Date;

        TimeSpan? shortest = null;
        var hours = CrawlerSetting.CrawlHours ?? new int[0];
        foreach (var hour in hours)
        {
            if (hour < 0 || hour > 23) continue;
            var candidate = today.AddHours(hour);
            if (candidate <= beijing) candidate = candidate.AddDays(1);
            var delta = candidate - beijing;
            if (shortest == null || delta < shortest) shortest = delta;
        }

        return shortest ?? TimeSpan.FromHours(1);
    }
}
