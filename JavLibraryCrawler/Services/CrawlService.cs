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
    /// 以 javlibrary 为 seed 的来源爬取：分类页按配置来源顺序爬取，每个番号再对所有其他来源互查。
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
    /// 多来源分页爬取核心：seed 来源提供更新列表，页面视频入库后再对其番号尝试所有其他来源
    /// （FabricateCodeAcrossSources），磁力只对首选行搜一次；某来源成功/失败互不阻断。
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
        CrawlTaskLog.Add(taskId, $"开始 {seed.SourceKey} 爬取任务，共 {pages} 页（将对其余来源互查）");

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

                                // 对该番号去其余来源互查（seed 行已被 GetUpdatesByPage 入库）
                                await FabricateCodeAcrossSources(video.Code, seed, taskId, pageCts.Token);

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

    /// <summary>
    /// 对一个番号去「seed 之外」的所有启用来源互查：各自原生 SearchByCode 反查、设置 site、入库，
    /// 并把互查得到的来源行也挂到当前任务。任一来源失败/空只记日志跳过，不阻断其他来源。
    /// </summary>
    private async Task FabricateCodeAcrossSources(string code, ISourceFetcher seed, int taskId, CancellationToken ct)
    {
        foreach (var src in _sources.Ordered())
        {
            if (object.ReferenceEquals(src, seed)) continue; // seed 行已由 GetUpdatesByPage 入库

            ct.ThrowIfCancellationRequested();
            try
            {
                var vids = await src.SearchByCode(code);
                var saved = 0;
                foreach (var v in vids)
                {
                    if (string.IsNullOrWhiteSpace(v.Code)) continue;
                    // 裸 stub（既无标题也无封面）不保存也不挂任务：它对卡片提供不了任何信息，
                    // 只会把「同番号 javlibrary 空行」塞进库和任务里，让详情页按 SitePref 取到空封面
                    // （该番号的完整 javbus 行已由 seed 或互查的另一来源入库）。
                    if (string.IsNullOrWhiteSpace(v.Title) && string.IsNullOrWhiteSpace(v.CoverImage)) continue;
                    v.Site = src.SiteId;
                    await _databaseService.UpsertVideo(v);
                    saved++;
                    if (taskId > 0)
                    {
                        var vid = await _databaseService.FindVideoId(v);
                        if (vid.HasValue) await _databaseService.AddVideoToTask(taskId, vid.Value);
                    }
                }
                CrawlTaskLog.Add(taskId, $"{code}: {src.SourceKey} 互查 {saved} 条");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户停止：取消要透传
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Reciprocal {Source} query for {Code} failed, skipping", src.SourceKey, code);
                CrawlTaskLog.Add(taskId, $"{code}: {src.SourceKey} 互查失败，跳过");
            }
        }
    }

    /// <summary>
    /// 按「具体 URL / 番号」抓取任务：入参是用户在 Chrome 打开的 javlibrary / javbus 详情页 URL
    /// （该 URL 由 StartTabsCrawl 预建任务行后传入）。对每个番号：按 URL 归属来源抓详情入库，
    /// 对其番号互查其余来源，再搜 sukebei 磁力取前 5 条落库，任务可被列表/详情页复用。
    /// </summary>
    public async Task<CrawlResult> RunTabsCrawlAsync(List<TabItem> items, CancellationToken ct, int existingTaskId)
    {
        var taskId = existingTaskId;
        var taskName = $"TABS_{DateTime.Now:yyyyMMdd_HHmmss}";
        var startTime = DateTime.Now;
        var processed = 0;
        var videosWithMagnets = 0;
        var totalMagnets = 0;

        _logger.LogInformation("Started tabs crawl task: {TaskName}, items: {Count}", taskName, items.Count);
        CrawlTaskLog.Add(taskId, $"开始按标签抓取任务，共 {items.Count} 个番号（将对其余来源互查）");

        try
        {
            var magnetDelayMs = Math.Max(0, CrawlerSetting.MagnetSearchDelayMs);

            for (var i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                var item = items[i];
                CrawlTaskLog.Add(taskId, $"[{i + 1}/{items.Count}] {item.Source}: {item.Url} 开始处理");

                try
                {
                    // 按 URL 归属来源抓详情并入库（GetVideoByUrl 内部已 UpsertVideo），返回的 Video 带 Code/URL
                    var src = _sources.TryGet(item.Source) ?? ResolveByHost(item.Url);
                    if (src == null)
                    {
                        CrawlTaskLog.Add(taskId, "跳过：无法识别来源 URL");
                        continue;
                    }

                    var video = await src.GetVideoByUrl(item.Url, ct);

                    if (video == null || string.IsNullOrWhiteSpace(video.Code))
                    {
                        CrawlTaskLog.Add(taskId, $"跳过：无法解析番号（{item.Url}）");
                        continue;
                    }

                    var code = video.Code.ToUpperInvariant();

                    // 先对番号互查其余来源，入库后才不会因跨源合并而把兄弟来源行写进本来源行
                    await FabricateCodeAcrossSources(code, src, taskId, ct);

                    var videoId = await _databaseService.FindVideoId(video);
                    if (videoId == null)
                    {
                        CrawlTaskLog.Add(taskId, $"{code}: 入库失败，跳过");
                        continue;
                    }

                    CrawlTaskLog.Add(taskId, $"{code}: 元数据已入库");
                    await _databaseService.AddVideoToTask(taskId, videoId.Value);
                    processed++;

                    if (magnetDelayMs > 0)
                    {
                        await Task.Delay(magnetDelayMs, ct);
                    }

                    CrawlTaskLog.Add(taskId, $"{code}: 开始搜索磁力");
                    var magnets = await _magnetSearchService.SearchMagnets(code, ct);

                    // 取文件大小可解析、值非零的，按大小倒序取前 5 条
                    var top5 = magnets
                        .Where(m => !string.IsNullOrWhiteSpace(m.MagnetUrl))
                        .Where(m => FileSizeParser.ParseToBytes(m.FileSize) > 0)
                        .OrderByDescending(m => FileSizeParser.ParseToBytes(m.FileSize))
                        .Take(5)
                        .ToList();

                    if (top5.Count > 0)
                    {
                        Interlocked.Increment(ref videosWithMagnets);
                        Interlocked.Add(ref totalMagnets, top5.Count);
                    }

                    CrawlTaskLog.Add(taskId, $"{code}: 磁力 {top5.Count} 条（按大小取前 5）");

                    foreach (var magnet in top5)
                    {
                        await _databaseService.AddMagnet(taskId, videoId.Value, magnet.MagnetUrl, magnet.FileSize);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // 用户停止：取消必须透传，不能被下面的宽 catch 吞掉
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to process tab item {Url}", item.Url);
                    CrawlTaskLog.Add(taskId, $"处理失败，跳过（{item.Url}）：{ex.Message}");
                }
            }

            ct.ThrowIfCancellationRequested();

            var duration = DateTime.Now - startTime;
            await _databaseService.EndCrawlTask(taskId, "completed");
            _logger.LogInformation("Completed tabs crawl task: {TaskName}", taskName);
            CrawlTaskLog.Add(taskId, $"完成: 处理 {processed} 个 / {videosWithMagnets} 个有磁力 / 共 {totalMagnets} 条磁力，耗时 {duration.TotalMinutes:F1} 分钟");

            _redisCacheService.ClearVideosCache();
            await _barkPushService.PushCrawlCompleted(duration, processed, videosWithMagnets, totalMagnets);

            return new CrawlResult
            {
                TaskId = taskId,
                TaskName = taskName,
                Source = "tabs",
                VideosUpdated = processed,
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
                _logger.LogInformation("Tabs crawl task cancelled by user: {TaskName}", taskName);
                await _databaseService.EndCrawlTask(taskId, "stopped");
                CrawlTaskLog.Add(taskId, "任务被用户停止");
                return new CrawlResult { TaskId = taskId, TaskName = taskName, Source = "tabs", Status = "stopped" };
            }

            _logger.LogError(ex, "Tabs crawl task failed: {TaskName}", taskName);
            await _databaseService.EndCrawlTask(taskId, "failed");
            CrawlTaskLog.Add(taskId, $"任务失败: {ex.Message}");
            return new CrawlResult { TaskId = taskId, TaskName = taskName, Source = "tabs", Status = "failed" };
        }
    }

    /// <summary>
    /// 按需单来源查询的多源版本：对配置的所有启用来源依次 SearchByCode（某来源失败/空不阻断其余），
    /// 每个来源返回的视频已带 site。返回结果按配置来源顺序排列。
    /// </summary>
    public async Task<List<Video>> SearchCodeAcrossSources(string code)
    {
        var all = new List<Video>();
        foreach (var src in _sources.Ordered())
        {
            try
            {
                var vids = await src.SearchByCode(code);
                foreach (var v in vids)
                {
                    v.Site = v.Site ?? src.SiteId;
                    all.Add(v);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Search {Code} on {Source} failed, skipping", code, src.SourceKey);
            }
        }
        return all;
    }

    /// <summary>
    /// 按详情页 URL 抓取的多源版本：先按 URL 归属来源抓详情入库，若得到番号再对其余来源互查，
    /// 最终返回归属来源的主视频（带 Site）。
    /// </summary>
    public async Task<Video?> VideoByUrlAcrossSources(string url)
    {
        var src = _sources.TryGet(ResolveByHost(url)?.SourceKey ?? "") ?? _sources.Ordered().FirstOrDefault();
        if (src == null) return null;

        var video = await src.GetVideoByUrl(url);
        if (video != null && !string.IsNullOrWhiteSpace(video.Code))
        {
            video.Site = video.Site ?? src.SiteId;
            await FabricateCodeAcrossSources(video.Code, src, 0, CancellationToken.None);
        }
        return video;
    }

    /// <summary>按 URL host 判断归属来源（匹配 SourceKey 子串，如 javbus/javlibrary）。</summary>
    private ISourceFetcher? ResolveByHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var u = url.ToLowerInvariant();
        foreach (var src in _sources.Ordered())
        {
            if (u.Contains(src.SourceKey.ToLowerInvariant())) return src;
        }
        return null;
    }
}