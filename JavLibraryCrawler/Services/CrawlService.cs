using System.Collections.Concurrent;
using JavLibraryCrawler.Models;

namespace JavLibraryCrawler.Services;

public class CrawlService
{
    private readonly SourceFetcherRegistry _sources;
    private readonly DatabaseService _databaseService;
    private readonly MagnetSearchService _magnetSearchService;
    private readonly BarkPushService _barkPushService;
    private readonly RedisCacheService _redisCacheService;
    private readonly ILogger<CrawlService> _logger;

    public CrawlService(
        SourceFetcherRegistry sources,
        DatabaseService databaseService,
        MagnetSearchService magnetSearchService,
        BarkPushService barkPushService,
        RedisCacheService redisCacheService,
        ILogger<CrawlService> logger)
    {
        _sources = sources;
        _databaseService = databaseService;
        _magnetSearchService = magnetSearchService;
        _barkPushService = barkPushService;
        _redisCacheService = redisCacheService;
        _logger = logger;
    }

    public class CrawlResult
    {
        public int TaskId { get; set; }
        public string TaskName { get; set; } = "";
        public string Source { get; set; } = "javlibrary";
        public int Pages { get; set; }
        public int VideosUpdated { get; set; }
        public int VideosWithMagnets { get; set; }
        public int TotalMagnets { get; set; }
        public TimeSpan Duration { get; set; }
        public string Status { get; set; } = "";
    }

    /// <summary>
    /// 按来源读取页数预算（Crawler:PageBudgets，默认 javlibrary=20 / javbus=10）；未配置返回 20。
    /// </summary>
    public int GetPageBudget(string sourceKey)
        => CrawlerSetting.PageBudgets.TryGetValue(sourceKey, out var b) && b > 0 ? b : 20;

    /// <summary>
    /// 以指定来源为 seed 的爬取：抓取该来源的更新列表与详情（不再跨来源互查）。
    /// </summary>
    public async Task<CrawlResult> RunCrawlAsync(int pages = 20, bool searchMagnets = true, CancellationToken ct = default, int? existingTaskId = null)
    {
        var seed = _sources.TryGet("javlibrary") ?? _sources.Ordered().FirstOrDefault();
        if (seed == null) throw new InvalidOperationException("无可用来源配置");
        return await RunCrawlPagesAsync(seed, pages, searchMagnets, ct, existingTaskId);
    }

    /// <summary>
    /// 以 javbus 为 seed 的来源爬取（互爬逻辑与 RunCrawlAsync 相同，只是先拿 javbus 的更新列表）。
    /// </summary>
    public async Task<CrawlResult> RunJavBusCrawlAsync(int pages = 20, bool searchMagnets = true, CancellationToken ct = default, int? existingTaskId = null)
    {
        var seed = _sources.TryGet("javbus") ?? _sources.Ordered().FirstOrDefault();
        if (seed == null) throw new InvalidOperationException("无可用来源配置");
        return await RunCrawlPagesAsync(seed, pages, searchMagnets, ct, existingTaskId);
    }

    /// <summary>
    /// 分页爬取核心：只抓 seed 来源自己的更新列表和详情，随后对番号搜索磁力；不跨来源互查。
    /// </summary>
    private async Task<CrawlResult> RunCrawlPagesAsync(ISourceFetcher seed, int pages, bool searchMagnets, CancellationToken ct, int? existingTaskId)
    {
        var startTime = DateTime.Now;
        var taskName = $"{seed.SourceKey.ToUpper()}_{startTime:yyyyMMdd_HHmmss}";
        // 调用方（比如 StartCrawl）可以预先 CreateCrawlTask 拿到 taskId，以便注册 CancellationToken。
        // existingTaskId 为 null 时按旧行为内部创建。
        var taskId = existingTaskId ?? await _databaseService.CreateCrawlTask(taskName, seed.SourceKey);

        // 定时任务（CrawlBackgroundService）不传 ct 且不预建任务行：这里自注册一个 CTS，
        // 让 stop endpoint（CrawlCancellationService.Cancel）能中断它——否则爬虫列表页的「停止」按钮无效。
        var selfRegistered = false;
        if (existingTaskId == null)
        {
            ct = CrawlCancellationService.Register(taskId);
            selfRegistered = true;
        }

        var videosUpdated = 0;
        var videosWithMagnets = 0;
        var totalMagnets = 0;
        var pageErrors = new List<string>();

        _logger.LogInformation("Started {Source} crawl task: {TaskName}, pages: {Pages}", seed.SourceKey, taskName, pages);
        CrawlTaskLog.Add(taskId, $"开始 {seed.SourceKey} 爬取任务，共 {pages} 页");

        // Push start notification
        await _barkPushService.PushCrawlStarted(pages, startTime.ToString("HH:mm:ss"));

        // 抓取目标域已由 OpenClash 规则固定到稳定节点（javbus.com / javlibrary.com /
        // dmm.co.jp / sukebei.nyaa.si 全部直指新加坡），无需再在开爬时切全局组——
        // 之前切「⚡ 最快线路」会选中不稳定节点（日本出口），连累封面等请求。
        try
        {
            for (int page = 1; page <= pages; page++)
            {
                // 每页顶部检查一次，最坏情况延迟一个 video + 一次 http 抓取
                ct.ThrowIfCancellationRequested();

                _logger.LogInformation("Crawling {Source} page {Page}/{Pages}", seed.SourceKey, page, pages);
                CrawlTaskLog.Add(taskId, $"抓取第 {page}/{pages} 页");

                try
                {
                    var result = await seed.GetUpdatesByPage(page, ct, taskId);

                    videosUpdated += result.Videos.Count;

                    // 页内视频的入库 + 磁力搜索并行（页面级并发 = 抓取 worker 数），页面抓取仍串行。
                    // 磁力搜索独立限流：sukebei 反爬对并发敏感，4 路并行曾触发整个出口 IP 被限流
                    // （所有 sukebei IP 连接被重置/超时）。并发上限 + 每次间隔压到安全速率，
                    // 页面抓取并发不受影响。单视频磁力失败已 try/catch 跳过；DB 写入异常抛到页级
                    // catch 整页跳过/重试。
                    var pageVideos = result.Videos.Where(v => !string.IsNullOrEmpty(v.Code)).ToList();
                    if (pageVideos.Count > 0)
                    {
                        var pageConcurrency = Math.Max(1, CrawlerSetting.BuiltinBrowserConcurrency);
                        var magnetConcurrency = Math.Max(1, CrawlerSetting.MagnetSearchConcurrency);
                        var magnetDelayMs = Math.Max(0, CrawlerSetting.MagnetSearchDelayMs);
                        using var pageCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var pageSemaphore = new SemaphoreSlim(pageConcurrency);
                        var magnetSemaphore = new SemaphoreSlim(magnetConcurrency);

                        var videoTasks = pageVideos.Select(async video =>
                        {
                            await pageSemaphore.WaitAsync(pageCts.Token);
                            try
                            {
                                // 每条 video 前再检查一次，便于快速响应停止
                                ct.ThrowIfCancellationRequested();

                                // 页内并行的进度提示：每个番号一开始处理就落日志，
                                // 避免只看结束日志而误以为任务卡住
                                CrawlTaskLog.Add(taskId, $"{video.Code}: 开始处理");

                                var videoId = await _databaseService.FindVideoId(video);
                                if (videoId == null)
                                {
                                    CrawlTaskLog.Add(taskId, $"{video.Code}: 跳过（库中无此番号）");
                                    return;
                                }

                                await _databaseService.AddVideoToTask(taskId, videoId.Value);

                                if (searchMagnets)
                                {
                                    // 磁力搜索在独立小并发上执行，并强制每次间隔，避免对 sukebei 的请求速率过高
                                    await magnetSemaphore.WaitAsync(pageCts.Token);
                                    try
                                    {
                                        if (magnetDelayMs > 0)
                                        {
                                            await Task.Delay(magnetDelayMs, pageCts.Token);
                                        }

                                        // 磁力搜索开始时也打印，便于判断是仍在抓取还是已卡住
                                        CrawlTaskLog.Add(taskId, $"{video.Code}: 开始搜索磁力");

                                        try
                                        {
                                            var magnets = await _magnetSearchService.SearchMagnets(video.Code, ct);

                                            if (magnets.Count > 0)
                                            {
                                                Interlocked.Increment(ref videosWithMagnets);
                                                Interlocked.Add(ref totalMagnets, magnets.Count);
                                            }

                                            CrawlTaskLog.Add(taskId, $"{video.Code}: 磁力 {magnets.Count} 条");

                                            foreach (var magnet in magnets)
                                            {
                                                await _databaseService.AddMagnet(taskId, videoId.Value, magnet.MagnetUrl, magnet.FileSize);
                                            }
                                        }
                                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                                        {
                                            // 用户停止：磁力搜索的取消要透传，不能被下面的宽 catch 吞掉
                                            throw;
                                        }
                                        catch (Exception ex)
                                        {
                                            _logger.LogWarning(ex, "Failed to search magnets for {Code}, skipping", video.Code);
                                            CrawlTaskLog.Add(taskId, $"{video.Code}: 磁力搜索失败，跳过");
                                        }
                                    }
                                    finally
                                    {
                                        magnetSemaphore.Release();
                                    }
                                }
                            }
                            finally
                            {
                                pageSemaphore.Release();
                            }
                        });

                        try
                        {
                            await Task.WhenAll(videoTasks);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            // 用户停止：取消要透传，不能被下面的宽 catch 吞掉
                            throw;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // 透传到外层统一处理，不要在这里吞
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error crawling {Source} page {Page}: {Message}", seed.SourceKey, page, ex.Message);
                    var pageError = $"第 {page}/{pages} 页抓取失败：{ex.Message}";
                    pageErrors.Add(pageError);
                    CrawlTaskLog.Add(taskId, pageError);
                }
            }

            if (videosUpdated == 0 && pageErrors.Count > 0)
            {
                var durationFailed = DateTime.Now - startTime;
                var reason = string.Join("；", pageErrors.Distinct());
                await _databaseService.EndCrawlTask(taskId, "failed");
                _logger.LogWarning("Crawl task failed ({Source}): {Reason}", seed.SourceKey, reason);
                CrawlTaskLog.Add(taskId, $"任务失败：所有页均未抓到视频（{reason}），耗时 {durationFailed.TotalMinutes:F1} 分钟");
                await _barkPushService.PushCrawlCompleted(durationFailed, 0, 0, 0);
                return new CrawlResult
                {
                    TaskId = taskId,
                    TaskName = taskName,
                    Source = seed.SourceKey,
                    Pages = pages,
                    VideosUpdated = 0,
                    VideosWithMagnets = 0,
                    TotalMagnets = 0,
                    Duration = durationFailed,
                    Status = "failed"
                };
            }

            var duration = DateTime.Now - startTime;
            await _databaseService.EndCrawlTask(taskId, "completed");
            _logger.LogInformation("Completed {Source} crawl task: {TaskName}", seed.SourceKey, taskName);
            CrawlTaskLog.Add(taskId, $"完成: {videosUpdated} 视频 / {videosWithMagnets} 条有磁力 / 共 {totalMagnets} 条磁力，耗时 {duration.TotalMinutes:F1} 分钟");

            // Clear videos cache after crawl completes
            _redisCacheService.ClearVideosCache();
            _logger.LogInformation("Cleared videos cache after crawl task");

            // Push completion notification
            await _barkPushService.PushCrawlCompleted(duration, videosUpdated, videosWithMagnets, totalMagnets);

            return new CrawlResult
            {
                TaskId = taskId,
                TaskName = taskName,
                Source = seed.SourceKey,
                Pages = pages,
                VideosUpdated = videosUpdated,
                VideosWithMagnets = videosWithMagnets,
                TotalMagnets = totalMagnets,
                Duration = duration,
                Status = "completed"
            };
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                _logger.LogInformation("Crawl task cancelled by user: {TaskName}", taskName);
                await _databaseService.EndCrawlTask(taskId, "stopped");
                CrawlTaskLog.Add(taskId, "任务被用户停止");

                return new CrawlResult
                {
                    TaskId = taskId,
                    TaskName = taskName,
                    Source = seed.SourceKey,
                    Pages = pages,
                    Status = "stopped"
                };
            }

            _logger.LogError(ex, "Crawl task failed: {TaskName}", taskName);
            await _databaseService.EndCrawlTask(taskId, "failed");
            CrawlTaskLog.Add(taskId, $"任务失败: {ex.Message}");

            return new CrawlResult
            {
                TaskId = taskId,
                TaskName = taskName,
                Source = seed.SourceKey,
                Pages = pages,
                Status = "failed"
            };
        }
        finally
        {
            if (selfRegistered)
            {
                CrawlCancellationService.Unregister(taskId);
            }
        }
    }

    private sealed class TabsCrawlCounters
    {
        public int Processed;
        public int VideosWithMagnets;
        public int TotalMagnets;
    }

    /// <summary>
    /// URL 任务：每个输入 URL 独立处理并容错。详情页抓该 AV；列表页逐页跟随站点 next 链接，
    /// 默认翻到末页，maxPages 有值时到上限停止。每个 AV 仍取按大小排序的前 5 条磁力。
    /// </summary>
    public async Task<CrawlResult> RunTabsCrawlAsync(
        List<TabItem> items,
        CancellationToken ct,
        int existingTaskId,
        int? maxPages = null,
        bool allowListPages = true)
    {
        var taskId = existingTaskId;
        var taskName = $"TABS_{DateTime.Now:yyyyMMdd_HHmmss}";
        var startTime = DateTime.Now;
        var counters = new TabsCrawlCounters();
        var seenCodes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        using var detailSemaphore = new SemaphoreSlim(Math.Max(1, CrawlerSetting.BuiltinBrowserConcurrency));
        using var magnetSemaphore = new SemaphoreSlim(Math.Max(1, CrawlerSetting.MagnetSearchConcurrency));
        var magnetDelayMs = Math.Max(0, CrawlerSetting.MagnetSearchDelayMs);

        _logger.LogInformation("Started URL crawl task: {TaskName}, items: {Count}, maxPages: {MaxPages}, allowLists: {AllowLists}",
            taskName, items.Count, maxPages, allowListPages);
        CrawlTaskLog.Add(taskId,
            $"开始 URL 任务，共 {items.Count} 个链接；列表页上限：{(maxPages.HasValue ? maxPages.Value + " 页" : "翻完所有页")}");

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                var item = items[i];
                var indexLabel = $"[{i + 1}/{items.Count}]";
                CrawlTaskLog.Add(taskId, $"{indexLabel} {item.Source}: {item.Url} 开始处理");

                var src = _sources.TryGet(item.Source) ?? ResolveByHost(item.Url);
                var currentUrl = CrawlUrlHelper.NormalizeAbsoluteUrl(item.Url);
                if (src == null || currentUrl.Length == 0)
                {
                    CrawlTaskLog.Add(taskId, $"{indexLabel} 跳过：不是有效的 JavLibrary / JavBus URL");
                    continue;
                }

                var visitedPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var pagesProcessed = 0;
                try
                {
                    while (currentUrl.Length > 0 && visitedPages.Add(currentUrl))
                    {
                        ct.ThrowIfCancellationRequested();
                        var page = await src.GetUrlPageAsync(currentUrl, ct, taskId);

                        if (string.Equals(page.Kind, "detail", StringComparison.OrdinalIgnoreCase))
                        {
                            if (page.Video == null)
                            {
                                CrawlTaskLog.Add(taskId, $"{indexLabel} 跳过：详情页无法解析 AV（{currentUrl}）");
                            }
                            else
                            {
                                CrawlTaskLog.Add(taskId, $"{indexLabel} 详情页识别为 {page.Video.Code}，开始入库并查找磁力");
                                await ProcessUrlTaskVideoAsync(
                                    page.Video, taskId, seenCodes, counters, magnetSemaphore, magnetDelayMs, ct);
                            }
                            break;
                        }

                        if (!string.Equals(page.Kind, "list", StringComparison.OrdinalIgnoreCase))
                        {
                            CrawlTaskLog.Add(taskId, $"{indexLabel} 跳过：页面不是可识别的详情页或列表页（{currentUrl}）");
                            break;
                        }

                        if (!allowListPages)
                        {
                            CrawlTaskLog.Add(taskId, $"{indexLabel} 跳过列表页：当前只处理详情页（{currentUrl}）");
                            break;
                        }

                        pagesProcessed++;
                        CrawlTaskLog.Add(taskId,
                            $"{indexLabel} {item.Source} 列表第 {pagesProcessed} 页：发现 {page.Videos.Count} 个 AV（{currentUrl}）");

                        var itemTasks = page.Videos.Select(async basic =>
                        {
                            await detailSemaphore.WaitAsync(ct);
                            try
                            {
                                ct.ThrowIfCancellationRequested();
                                Video? detail = null;
                                if (!string.IsNullOrWhiteSpace(basic.Url))
                                {
                                    try
                                    {
                                        detail = await src.GetVideoByUrl(basic.Url, ct);
                                    }
                                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                                    {
                                        throw;
                                    }
                                    catch (Exception ex)
                                    {
                                        _logger.LogWarning(ex, "List item detail failed: {Url}", basic.Url);
                                        CrawlTaskLog.Add(taskId, $"{basic.Code}: 详情抓取失败，尝试使用列表页信息");
                                    }
                                }

                                var video = detail ?? basic;
                                if (video != null && string.IsNullOrWhiteSpace(video.Code) && !string.IsNullOrWhiteSpace(basic.Code))
                                    video.Code = basic.Code;
                                await ProcessUrlTaskVideoAsync(
                                    video, taskId, seenCodes, counters, magnetSemaphore, magnetDelayMs, ct);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Failed to process list item {Code} / {Url}", basic.Code, basic.Url);
                                CrawlTaskLog.Add(taskId, $"跳过条目（{basic.Code ?? basic.Url}）：{ex.Message}");
                            }
                            finally
                            {
                                detailSemaphore.Release();
                            }
                        });
                        await Task.WhenAll(itemTasks);

                        if (page.Videos.Count == 0)
                        {
                            CrawlTaskLog.Add(taskId, $"{indexLabel} 当前列表页没有视频，停止该链接");
                            break;
                        }

                        if (maxPages.HasValue && pagesProcessed >= maxPages.Value)
                        {
                            CrawlTaskLog.Add(taskId, $"{indexLabel} 已达到最高抓取页数 {maxPages.Value}，停止该列表");
                            break;
                        }

                        var nextUrl = CrawlUrlHelper.NormalizeAbsoluteUrl(page.NextPageUrl);
                        if (nextUrl.Length == 0)
                        {
                            CrawlTaskLog.Add(taskId, $"{indexLabel} 已到列表末页（共处理 {pagesProcessed} 页）");
                            break;
                        }
                        if (visitedPages.Contains(nextUrl))
                        {
                            CrawlTaskLog.Add(taskId, $"{indexLabel} 下一页地址重复，停止该列表（{nextUrl}）");
                            break;
                        }
                        currentUrl = nextUrl;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to process URL item {Url}", item.Url);
                    CrawlTaskLog.Add(taskId, $"{indexLabel} 处理失败，跳过该链接（{item.Url}）：{ex.Message}");
                }
            }

            ct.ThrowIfCancellationRequested();

            var duration = DateTime.Now - startTime;
            await _databaseService.EndCrawlTask(taskId, "completed");
            _logger.LogInformation("Completed URL crawl task: {TaskName}", taskName);
            CrawlTaskLog.Add(taskId,
                $"完成: 处理 {counters.Processed} 个唯一 AV / {counters.VideosWithMagnets} 个有磁力 / 共 {counters.TotalMagnets} 条磁力，耗时 {duration.TotalMinutes:F1} 分钟");

            _redisCacheService.ClearVideosCache();
            await _barkPushService.PushCrawlCompleted(duration, counters.Processed, counters.VideosWithMagnets, counters.TotalMagnets);

            return new CrawlResult
            {
                TaskId = taskId,
                TaskName = taskName,
                Source = "tabs",
                VideosUpdated = counters.Processed,
                VideosWithMagnets = counters.VideosWithMagnets,
                TotalMagnets = counters.TotalMagnets,
                Duration = duration,
                Status = "completed"
            };
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                _logger.LogInformation("URL crawl task cancelled by user: {TaskName}", taskName);
                await _databaseService.EndCrawlTask(taskId, "stopped");
                CrawlTaskLog.Add(taskId, "任务被用户停止");
                return new CrawlResult { TaskId = taskId, TaskName = taskName, Source = "tabs", Status = "stopped" };
            }

            _logger.LogError(ex, "URL crawl task failed: {TaskName}", taskName);
            await _databaseService.EndCrawlTask(taskId, "failed");
            CrawlTaskLog.Add(taskId, $"任务失败: {ex.Message}");
            return new CrawlResult { TaskId = taskId, TaskName = taskName, Source = "tabs", Status = "failed" };
        }
    }

    private async Task ProcessUrlTaskVideoAsync(
        Video? video,
        int taskId,
        ConcurrentDictionary<string, byte> seenCodes,
        TabsCrawlCounters counters,
        SemaphoreSlim magnetSemaphore,
        int magnetDelayMs,
        CancellationToken ct)
    {
        if (video == null || string.IsNullOrWhiteSpace(video.Code))
        {
            CrawlTaskLog.Add(taskId, $"跳过：无法解析番号（{video?.Url ?? ""}）");
            return;
        }

        var code = video.Code.Trim().ToUpperInvariant();
        if (!seenCodes.TryAdd(code, 0))
        {
            CrawlTaskLog.Add(taskId, $"{code}: 本次任务已处理，跳过重复项");
            return;
        }

        try
        {
            await _databaseService.UpsertVideo(video);
            var videoId = await _databaseService.FindVideoId(video);
            if (videoId == null)
            {
                seenCodes.TryRemove(code, out _);
                CrawlTaskLog.Add(taskId, $"{code}: 入库失败，跳过");
                return;
            }

            CrawlTaskLog.Add(taskId, $"{code}: 元数据已入库");
            await _databaseService.AddVideoToTask(taskId, videoId.Value);
            Interlocked.Increment(ref counters.Processed);

            CrawlTaskLog.Add(taskId, $"{code}: 开始搜索磁力");
            await magnetSemaphore.WaitAsync(ct);
            try
            {
                if (magnetDelayMs > 0) await Task.Delay(magnetDelayMs, ct);
                var magnets = await _magnetSearchService.SearchMagnets(code, ct);
                var top5 = magnets
                    .Where(m => !string.IsNullOrWhiteSpace(m.MagnetUrl))
                    .Where(m => FileSizeParser.ParseToBytes(m.FileSize) > 0)
                    .OrderByDescending(m => FileSizeParser.ParseToBytes(m.FileSize))
                    .Take(5)
                    .ToList();

                if (top5.Count > 0)
                {
                    Interlocked.Increment(ref counters.VideosWithMagnets);
                    Interlocked.Add(ref counters.TotalMagnets, top5.Count);
                }
                CrawlTaskLog.Add(taskId, $"{code}: 磁力 {top5.Count} 条（按大小取前 5）");
                foreach (var magnet in top5)
                {
                    await _databaseService.AddMagnet(taskId, videoId.Value, magnet.MagnetUrl, magnet.FileSize);
                }
            }
            finally
            {
                magnetSemaphore.Release();
            }
        }
        catch
        {
            seenCodes.TryRemove(code, out _);
            throw;
        }
    }

    /// <summary>按 URL 的严格域名判断归属来源（只接受 javlibrary.com / javbus.com 及其子域）。</summary>
    private ISourceFetcher? ResolveByHost(string? url)
    {
        if (!CrawlUrlHelper.TryClassifySource(url, out var source, out _)) return null;
        return _sources.TryGet(source);
    }
}
