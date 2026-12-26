using System.Diagnostics;

namespace JavLibraryCrawler.Services;

/// <summary>一次来源扫描的结果（供日志 / API 返回）。</summary>
public class ScanOutcome
{
    public string Source { get; set; } = "";
    public bool Success { get; set; }
    public bool Skipped { get; set; }
    /// <summary>本次跳过是否因为 Windows 媒体主机离线（依赖它的服务可据此提示/提供唤醒入口）。</summary>
    public bool HostOffline { get; set; }
    public string Message { get; set; } = "";
    public int Scanned { get; set; }
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Removed { get; set; }
    public int Preserved { get; set; }
    public int Unchanged { get; set; }
    public long DurationMs { get; set; }
}

/// <summary>
/// AV 文件索引同步（替代旧的 LocalSyncService / local_videos 表）：
///   - 爬虫启动时立即扫描一次；之后每 2 小时一次；
///   - 本地：Everything 扫描 G–P 盘的 keep/fin/removefolder/renamed/download（递归）；
///     Windows 未开机 / Everything 不可达时跳过，不修改 Redis 旧数据；
///   - 115：扫描根目录 av 文件夹下所有 AV；115 不可用时跳过/失败，不阻塞其它任务，保留 Redis 旧数据；
///   - 任一部分失败都不提交该来源的半份快照；成功结果少于旧缓存总数时不删除旧条目；
///   - 两部分结果写入 <see cref="AvFileIndexService"/>（Redis，无过期时间，按来源区分）。
/// </summary>
public class AvFileSyncService : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(2);
    private static readonly TimeSpan CloudScanTimeout = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan StartupRetryDelay = TimeSpan.FromSeconds(20);
    private const int StartupMaxAttempts = 8;
    /// <summary>定时自动唤醒（AutoWakeOnSync 开启）时等待 Windows 主机上线的上限。</summary>
    public static readonly TimeSpan AutoWakeWaitTimeout = TimeSpan.FromMinutes(3);
    private const string ScheduledReason = "定时";

    private readonly EverythingService _everything;
    private readonly AvFileIndexService _index;
    private readonly IEnumerable<ICloudAvScanner> _scanners;
    private readonly IHostPowerGate? _powerGate;
    private readonly ILogger<AvFileSyncService> _logger;
    private readonly SemaphoreSlim _everythingLock = new(1, 1);
    private readonly SemaphoreSlim _cloudLock = new(1, 1);

    public AvFileSyncService(
        EverythingService everything,
        AvFileIndexService index,
        IEnumerable<ICloudAvScanner> scanners,
        ILogger<AvFileSyncService> logger,
        IEnumerable<IHostPowerGate>? powerGates = null)
    {
        _everything = everything;
        _index = index;
        _scanners = scanners ?? Enumerable.Empty<ICloudAvScanner>();
        _logger = logger;
        _powerGate = powerGates?.FirstOrDefault();
    }

    public bool IsScanning(string source)
    {
        return source.ToLowerInvariant() switch
        {
            AvFileSources.Everything => _everythingLock.CurrentCount == 0,
            AvFileSources.D115 => _cloudLock.CurrentCount == 0,
            _ => false
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AV 文件索引同步服务启动：启动扫描一次，之后每 {Hours} 小时一次", Interval.TotalHours);
        if (stoppingToken.IsCancellationRequested) return;

        await RunStartupCycleAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            await RunCycleAsync("定时", stoppingToken);
        }
    }

    private async Task RunCycleAsync(string reason, CancellationToken ct)
    {
        try
        {
            // 两个来源并发、互不阻塞：任一失败（或长时间扫描）都不影响另一个
            await Task.WhenAll(
                RunEverythingScanAsync(reason, ct),
                Run115ScanAsync(reason, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AV 文件索引同步周期异常（{Reason}）", reason);
        }
    }

    private async Task RunStartupCycleAsync(CancellationToken ct)
    {
        try
        {
            // 开机时本地 SMB 挂载可能晚于引擎启动；本地来源失败时在后台有界重试，
            // 不等待 115 扫描结束，也不覆盖任何旧索引。
            await Task.WhenAll(
                RunEverythingStartupWithRetryAsync(ct),
                Run115ScanAsync("启动", ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AV 文件索引启动同步异常");
        }
    }

    private async Task<ScanOutcome> RunEverythingStartupWithRetryAsync(CancellationToken ct)
    {
        ScanOutcome outcome = new() { Source = AvFileSources.Everything, Success = false };
        for (var attempt = 1; attempt <= StartupMaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var reason = attempt == 1 ? "启动" : $"启动重试 {attempt}/{StartupMaxAttempts}";
            outcome = await RunEverythingScanAsync(reason, ct);
            if (outcome.Success || outcome.Skipped || outcome.HostOffline) return outcome;
            if (attempt >= StartupMaxAttempts) return outcome;

            _logger.LogInformation(
                "本地索引启动扫描暂未成功，{Delay}s 后重试（{Attempt}/{MaxAttempts}）：{Message}",
                StartupRetryDelay.TotalSeconds, attempt + 1, StartupMaxAttempts, outcome.Message);
            await Task.Delay(StartupRetryDelay, ct);
        }
        return outcome;
    }

    /// <summary>按来源执行一次扫描（供 API 手动触发）。</summary>
    public async Task<ScanOutcome> ScanSourceAsync(
        string source, string reason, CancellationToken ct = default, bool allowShrink = false)
    {
        return source.ToLowerInvariant() switch
        {
            AvFileSources.Everything => await RunEverythingScanAsync(reason, ct, allowShrink),
            AvFileSources.D115 => await Run115ScanAsync(reason, ct, allowShrink),
            _ => new ScanOutcome { Source = source, Success = false, Message = $"未知来源 {source}" }
        };
    }

    private async Task<ScanOutcome> RunEverythingScanAsync(string reason, CancellationToken ct, bool allowShrink = false)
    {
        if (!await _everythingLock.WaitAsync(0, ct))
        {
            return new ScanOutcome { Source = AvFileSources.Everything, Skipped = true, Message = "Everything 扫描已在进行中" };
        }
        var sw = Stopwatch.StartNew();
        var prev = await _index.GetMetaAsync(AvFileSources.Everything);
        try
        {
            // Windows 主机在线门禁：仅当启用了远程电源在线检测时生效（未启用/未配置时不拦截，保持旧行为）。
            // 主机离线时快速跳过本地（Everything/SMB 内置）扫描并保留 Redis 旧数据，避免数百秒的连接等待。
            if (_powerGate != null && _powerGate.IsMonitoringEnabled)
            {
                var offline = await _powerGate.GetOfflineInfoAsync(ct);
                if (offline != null)
                {
                    var offlineReason = string.IsNullOrWhiteSpace(offline.Reason) ? "Windows 主机离线" : offline.Reason;
                    var allowAutoWake = _powerGate.AutoWakeOnSync && string.Equals(reason, ScheduledReason, StringComparison.Ordinal);
                    if (allowAutoWake)
                    {
                        _logger.LogInformation("Windows 主机离线（{Reason}），已开启定时自动唤醒：发送 WOL 并等待上线（最多 {Timeout}s）", offlineReason, AutoWakeWaitTimeout.TotalSeconds);
                        var wake = await _powerGate.WakeAndWaitOnlineAsync(AutoWakeWaitTimeout, ct);
                        if (!wake.Online)
                        {
                            var wakeMsg = string.IsNullOrWhiteSpace(wake.Message) ? "自动唤醒未成功" : wake.Message;
                            var msg = $"{offlineReason}；定时自动唤醒未成功（{wakeMsg}），跳过本地索引扫描并保留 Redis 旧数据";
                            await SaveFailureMetaAsync(AvFileSources.Everything, prev, msg, sw.ElapsedMilliseconds);
                            _logger.LogWarning("Everything/本地扫描跳过（{Reason}）：{Message}", reason, msg);
                            return new ScanOutcome
                            {
                                Source = AvFileSources.Everything,
                                Skipped = true,
                                HostOffline = true,
                                Message = msg,
                                DurationMs = sw.ElapsedMilliseconds
                            };
                        }
                        _logger.LogInformation("Windows 主机已上线（等待 {Ms}ms），继续本地索引扫描（{Reason}）", wake.WaitedMs, reason);
                    }
                    else
                    {
                        var msg = $"{offlineReason}：跳过本地索引扫描并保留 Redis 旧数据";
                        await SaveFailureMetaAsync(AvFileSources.Everything, prev, msg, sw.ElapsedMilliseconds);
                        _logger.LogInformation("Everything/本地扫描跳过（{Reason}）：{Message}", reason, msg);
                        return new ScanOutcome
                        {
                            Source = AvFileSources.Everything,
                            Skipped = true,
                            HostOffline = true,
                            Message = msg,
                            DurationMs = sw.ElapsedMilliseconds
                        };
                    }
                }
            }

            if (EverythingService.UseBuiltin)
            {
                return await RunBuiltinLocalScanAsync(reason, prev, sw, ct, allowShrink);
            }
            var baseUrl = CrawlerSetting.EverythingBaseUrl;
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                var msg = "Everything 未配置（Crawler:EverythingBaseUrl 为空）";
                await SaveFailureMetaAsync(AvFileSources.Everything, prev, msg, sw.ElapsedMilliseconds);
                _logger.LogWarning("Everything 扫描跳过（{Reason}）：{Message}，保留 Redis 旧数据", reason, msg);
                return new ScanOutcome { Source = AvFileSources.Everything, Skipped = true, Message = msg, DurationMs = sw.ElapsedMilliseconds };
            }

            if (!await _everything.IsServiceAvailable())
            {
                var msg = $"Everything 不可达（{baseUrl}，Windows 可能未开机）";
                await SaveFailureMetaAsync(AvFileSources.Everything, prev, msg, sw.ElapsedMilliseconds);
                _logger.LogInformation("Everything 扫描跳过（{Reason}）：{Message}，保留 Redis 旧数据", reason, msg);
                return new ScanOutcome { Source = AvFileSources.Everything, Skipped = true, Message = msg, DurationMs = sw.ElapsedMilliseconds };
            }

            var drives = CrawlerSetting.EverythingTargetDrives
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim()[0])
                .Distinct()
                .ToArray();
            var folders = CrawlerSetting.EverythingTargetFolders
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(f => f.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (drives.Length == 0 || folders.Length == 0)
            {
                throw new InvalidOperationException("Everything 目标盘符/文件夹未配置");
            }

            var scanned = new Dictionary<string, AvFileEntry>(StringComparer.OrdinalIgnoreCase);
            // 扫描前的每盘条目数：用于识别「盘未挂载/Everything 索引异常返回 0 条」，
            // 避免把整盘旧数据误当成已删除清空（只有成功扫描且确实为空才允许删）。
            var previousDriveCounts = await _index.GetDriveCountsAsync(AvFileSources.Everything);
            var scannedDriveCounts = new Dictionary<char, int>();
            foreach (var drive in drives)
            {
                int driveFileCount = 0;
                foreach (var folder in folders)
                {
                    ct.ThrowIfCancellationRequested();
                    // 严格模式：任一查询失败即抛异常 → 整次扫描作废，保留 Redis 旧数据
                    var files = await _everything.SearchVideosInFolderStrictAsync(drive, folder);
                    foreach (var f in files)
                    {
                        var id = f.FilePath;
                        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(f.FileName)) continue;
                        driveFileCount++;
                        scanned[id] = new AvFileEntry
                        {
                            Code = AvFileCode.ExtractCode(f.FileName),
                            FileName = f.FileName,
                            FileSize = f.FileSize,
                            Source = AvFileSources.Everything,
                            Path = f.FilePath,
                            Id = id,
                            DriveLetter = f.DriveLetter.ToString(),
                            FolderName = folder
                        };
                    }
                }
                scannedDriveCounts[drive] = driveFileCount;
                if (!allowShrink && driveFileCount == 0 && previousDriveCounts != null &&
                    previousDriveCounts.TryGetValue(drive, out var prevCount) && prevCount > 0)
                {
                    throw new InvalidOperationException(
                        $"盘 {drive}: 扫描结果为 0 条（之前有 {prevCount} 条），疑似盘未挂载或索引异常，已放弃本次更新并保留 Redis 旧数据");
                }
            }

            var applied = await _index.ApplyScanResultAsync(AvFileSources.Everything, scanned, ct, allowShrink);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var meta = new AvFileSyncMeta
            {
                Source = AvFileSources.Everything,
                LastAttemptAt = now,
                LastSuccessAt = now,
                Ok = true,
                Count = applied.Total,
                WithCode = applied.WithCode,
                Added = applied.Added,
                Updated = applied.Updated,
                Removed = applied.Removed,
                Preserved = applied.Preserved,
                Unchanged = applied.Unchanged,
                DurationMs = sw.ElapsedMilliseconds,
                Error = null
            };
            await _index.UpdateMetaAsync(meta);
            _logger.LogInformation(
                "Everything 扫描完成（{Reason}）：本次命中 {Scanned}，索引共 {Count} 个视频（有番号 {WithCode}），新增 {Added}，更新 {Updated}，删除 {Removed}，未变 {Unchanged}，缩量保护保留 {Preserved}，耗时 {Ms}ms",
                reason, applied.Scanned, meta.Count, meta.WithCode, meta.Added, meta.Updated, meta.Removed, meta.Unchanged, applied.Preserved, meta.DurationMs);
            return new ScanOutcome
            {
                Source = AvFileSources.Everything,
                Success = true,
                Message = "Everything 扫描完成",
                Scanned = applied.Scanned,
                Added = applied.Added,
                Updated = applied.Updated,
                Removed = applied.Removed,
                Preserved = applied.Preserved,
                Unchanged = applied.Unchanged,
                DurationMs = meta.DurationMs
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SaveFailureMetaAsync(AvFileSources.Everything, prev, ex.Message, sw.ElapsedMilliseconds);
            _logger.LogWarning(ex, "Everything 扫描失败（{Reason}），保留 Redis 旧数据", reason);
            return new ScanOutcome
            {
                Source = AvFileSources.Everything,
                Success = false,
                Message = ex.Message,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            _everythingLock.Release();
        }
    }

    /// <summary>内置文件系统索引扫描（跨平台，不依赖 Everything）：扫描驱动器配置的全部约定俗成文件夹。</summary>
    private async Task<ScanOutcome> RunBuiltinLocalScanAsync(
        string reason, AvFileSyncMeta prev, Stopwatch sw, CancellationToken ct, bool allowShrink = false)
    {
        try
        {
            var roots = CrawlerSetting.LocalScanFolders
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (roots.Count == 0)
            {
                var msg = "内置搜索未配置扫描目录（驱动器配置为空）";
                await SaveFailureMetaAsync(AvFileSources.Everything, prev, msg, sw.ElapsedMilliseconds);
                _logger.LogWarning("内置本地扫描跳过（{Reason}）：{Message}，保留 Redis 旧数据", reason, msg);
                return new ScanOutcome { Source = AvFileSources.Everything, Skipped = true, Message = msg, DurationMs = sw.ElapsedMilliseconds };
            }
            var previousEntries = await _index.GetEntriesAsync(AvFileSources.Everything);
            var previousRootCounts = roots.ToDictionary(
                root => root,
                root => previousEntries.Count(e => IsPathUnderRoot(e.Path, root)),
                StringComparer.OrdinalIgnoreCase);
            var (scanned, unreadableMetadataCount, unreadableMetadataSamples) = await Task.Run(() =>
            {
                var dict = new Dictionary<string, AvFileEntry>(StringComparer.OrdinalIgnoreCase);
                var failures = new List<string>();
                var unreadableSamples = new List<string>();
                var unreadableCount = 0;
                foreach (var root in roots)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Directory.Exists(root))
                    {
                        if (previousRootCounts.TryGetValue(root, out var prevRootCount) && prevRootCount > 0)
                            failures.Add($"扫描目录不存在（旧索引 {prevRootCount} 条）：{root}");
                        continue;
                    }
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                        {
                            ct.ThrowIfCancellationRequested();
                            var ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
                            if (!EverythingService.IsVideoExtension(ext)) continue;
                            var name = Path.GetFileName(file);
                            if (string.IsNullOrEmpty(name)) continue;
                            // 超长 SMB 路径可能无法读取 Length；文件路径本身已枚举成功，大小未知按 0 记录，
                            // 不因此让整盘扫描永久失败（也不会删除该条目）。
                            long size = 0;
                            try { size = new FileInfo(file).Length; }
                            catch (Exception ex)
                            {
                                unreadableCount++;
                                if (unreadableSamples.Count < 20) unreadableSamples.Add($"{file}：{ex.Message}");
                            }
                            var dir = Path.GetDirectoryName(file) ?? root;
                            var folderName = Path.GetFileName(dir) ?? "";
                            var driveName = Path.GetFileName(Path.GetDirectoryName(dir) ?? "") ?? "";
                            dict[file] = new AvFileEntry
                            {
                                Code = AvFileCode.ExtractCode(name),
                                FileName = name,
                                FileSize = size,
                                Source = AvFileSources.Everything,
                                Path = file,
                                Id = file,
                                DriveLetter = driveName.Length > 0 ? driveName.Substring(0, 1) : "",
                                FolderName = folderName
                            };
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        failures.Add($"扫描目录失败：{root}：{ex.Message}");
                    }
                }
                if (failures.Count > 0)
                    throw new IOException("内置本地扫描不完整，放弃本次更新并保留 Redis 旧数据：" + string.Join("；", failures.Take(5)));
                return (dict, unreadableCount, unreadableSamples);
            }, ct);

            if (!allowShrink && scanned.Count == 0 && prev != null && prev.Count > 0)
            {
                throw new InvalidOperationException(
                    $"内置本地扫描结果为 0 条（之前有 {prev.Count} 条），疑似驱动器未挂载/目录不可读，已放弃本次更新并保留 Redis 旧数据");
            }

            var applied = await _index.ApplyScanResultAsync(AvFileSources.Everything, scanned, ct, allowShrink);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var meta = new AvFileSyncMeta
            {
                Source = AvFileSources.Everything,
                LastAttemptAt = now,
                LastSuccessAt = now,
                Ok = true,
                Count = applied.Total,
                WithCode = applied.WithCode,
                Added = applied.Added,
                Updated = applied.Updated,
                Removed = applied.Removed,
                Preserved = applied.Preserved,
                Unchanged = applied.Unchanged,
                UnreadableMetadataCount = unreadableMetadataCount,
                UnreadableMetadataSamples = unreadableMetadataSamples,
                DurationMs = sw.ElapsedMilliseconds,
                Error = null
            };
            await _index.UpdateMetaAsync(meta);
            _logger.LogInformation(
                "内置本地扫描完成（{Reason}）：本次命中 {Scanned}，索引共 {Count} 个视频（有番号 {WithCode}），新增 {Added}，更新 {Updated}，删除 {Removed}，未变 {Unchanged}，缩量保护保留 {Preserved}，耗时 {Ms}ms",
                reason, applied.Scanned, meta.Count, meta.WithCode, meta.Added, meta.Updated, meta.Removed, meta.Unchanged, applied.Preserved, meta.DurationMs);
            if (unreadableMetadataCount > 0)
                _logger.LogWarning("内置本地扫描有 {Count} 个文件路径已枚举但无法读取大小（首个：{Sample}）", unreadableMetadataCount, unreadableMetadataSamples[0]);
            return new ScanOutcome
            {
                Source = AvFileSources.Everything,
                Success = true,
                Message = "内置本地扫描完成",
                Scanned = applied.Scanned,
                Added = applied.Added,
                Updated = applied.Updated,
                Removed = applied.Removed,
                Preserved = applied.Preserved,
                Unchanged = applied.Unchanged,
                DurationMs = meta.DurationMs
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await SaveFailureMetaAsync(AvFileSources.Everything, prev, ex.Message, sw.ElapsedMilliseconds);
            _logger.LogWarning(ex, "内置本地扫描失败（{Reason}），保留 Redis 旧数据", reason);
            return new ScanOutcome { Source = AvFileSources.Everything, Success = false, Message = ex.Message, DurationMs = sw.ElapsedMilliseconds };
        }
    }

    private async Task<ScanOutcome> Run115ScanAsync(string reason, CancellationToken ct, bool allowShrink = false)
    {
        var scanner = _scanners.FirstOrDefault(s =>
            string.Equals(s.SourceName, AvFileSources.D115, StringComparison.OrdinalIgnoreCase));
        if (scanner == null)
        {
            // 宿主未注册 115 扫描器（例如 WinForms remote 模式只注册本地服务）——安静跳过
            return new ScanOutcome { Source = AvFileSources.D115, Skipped = true, Message = "未注册 115 扫描器" };
        }
        if (!await _cloudLock.WaitAsync(0, ct))
        {
            return new ScanOutcome { Source = AvFileSources.D115, Skipped = true, Message = "115 扫描已在进行中" };
        }
        var sw = Stopwatch.StartNew();
        var prev = await _index.GetMetaAsync(AvFileSources.D115);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(CloudScanTimeout);

            var files = await scanner.ScanAsync(msg => _logger.LogInformation("[115 扫描] {Message}", msg), timeoutCts.Token);
            var scanned = new Dictionary<string, AvFileEntry>(StringComparer.Ordinal);
            foreach (var f in files)
            {
                if (string.IsNullOrWhiteSpace(f.Id)) continue;
                scanned[f.Id] = new AvFileEntry
                {
                    Code = AvFileCode.ExtractCode(f.FileName),
                    FileName = f.FileName,
                    FileSize = f.FileSize,
                    Source = AvFileSources.D115,
                    Path = f.FolderPath,
                    Id = f.Id
                };
            }

            // 空结果保护：之前有数据但这次扫到 0 条（文件夹被改名/接口异常等），不当作全部删除
            if (!allowShrink && scanned.Count == 0 && prev != null && prev.Count > 0)
            {
                throw new InvalidOperationException(
                    $"115 扫描结果为 0 条（之前有 {prev.Count} 条），疑似接口异常或 AV 文件夹被移动，已放弃本次更新并保留 Redis 旧数据");
            }

            var applied = await _index.ApplyScanResultAsync(AvFileSources.D115, scanned, ct, allowShrink);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var meta = new AvFileSyncMeta
            {
                Source = AvFileSources.D115,
                LastAttemptAt = now,
                LastSuccessAt = now,
                Ok = true,
                Count = applied.Total,
                WithCode = applied.WithCode,
                Added = applied.Added,
                Updated = applied.Updated,
                Removed = applied.Removed,
                Preserved = applied.Preserved,
                Unchanged = applied.Unchanged,
                DurationMs = sw.ElapsedMilliseconds,
                Error = null
            };
            await _index.UpdateMetaAsync(meta);
            _logger.LogInformation(
                "115 扫描完成（{Reason}）：本次命中 {Scanned}，索引共 {Count} 个视频（有番号 {WithCode}），新增 {Added}，更新 {Updated}，删除 {Removed}，未变 {Unchanged}，缩量保护保留 {Preserved}，耗时 {Ms}ms",
                reason, applied.Scanned, meta.Count, meta.WithCode, meta.Added, meta.Updated, meta.Removed, meta.Unchanged, applied.Preserved, meta.DurationMs);
            return new ScanOutcome
            {
                Source = AvFileSources.D115,
                Success = true,
                Message = "115 扫描完成",
                Scanned = applied.Scanned,
                Added = applied.Added,
                Updated = applied.Updated,
                Removed = applied.Removed,
                Preserved = applied.Preserved,
                Unchanged = applied.Unchanged,
                DurationMs = meta.DurationMs
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SaveFailureMetaAsync(AvFileSources.D115, prev, ex.Message, sw.ElapsedMilliseconds);
            _logger.LogWarning(ex, "115 扫描失败/不可用（{Reason}），保留 Redis 旧数据", reason);
            return new ScanOutcome
            {
                Source = AvFileSources.D115,
                Success = false,
                Message = ex.Message,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            _cloudLock.Release();
        }
    }

    /// <summary>失败时只更新 meta（保留上次成功时间与数量），不触碰 entries / byCode。</summary>
    private async Task SaveFailureMetaAsync(string source, AvFileSyncMeta? prev, string error, long durationMs)
    {
        try
        {
            await _index.UpdateMetaAsync(new AvFileSyncMeta
            {
                Source = source,
                LastAttemptAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                LastSuccessAt = prev?.LastSuccessAt,
                Ok = false,
                Count = prev?.Count ?? 0,
                WithCode = prev?.WithCode ?? 0,
                Preserved = prev?.Preserved ?? 0,
                UnreadableMetadataCount = prev?.UnreadableMetadataCount ?? 0,
                UnreadableMetadataSamples = prev?.UnreadableMetadataSamples ?? new(),
                DurationMs = durationMs,
                Error = error
            });
        }
        catch { /* meta 写失败不影响保留旧数据 */ }
    }

    private static bool IsPathUnderRoot(string path, string root)
    {
        var normalizedRoot = root.Length > 1
            ? root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : root;
        if (normalizedRoot.Length == 0) return false;
        if (string.Equals(path, normalizedRoot, StringComparison.OrdinalIgnoreCase)) return true;
        return path.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(normalizedRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
