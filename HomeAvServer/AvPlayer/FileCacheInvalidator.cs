using JavLibraryCrawler;
using JavLibraryCrawler.Services;
using Managers;
using Managers.Models;
using Managers.Helper;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 文件变更（移动/删除/重命名/清理/补封面/字幕生成等）后的服务端缓存清理：
/// 清除卡片库 Redis 缓存、刷新 AvPlayer 视频扫描缓存并触发本地文件索引重扫。
/// 采用后台去抖执行，不阻塞文件操作响应。
/// </summary>
public static class FileCacheInvalidator
{
    private static int _running;

    /// <summary>字幕生成新增 -C 文件：直接加入卡片库、视频扫描缓存，不做全量清空。</summary>
    public static void NotifySubtitleCreated(string sourcePath, string outPath)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                AvPlayerService.CurrentScanner?.AddOrUpdateFile(outPath);
                var redis = new RedisClient();
                var cachedItems = await redis.GetASync<List<PlayTabFileItem>>(FileManager.PlayTabFileItemsRedisKey);
                if (cachedItems != null && cachedItems.Count > 0 &&
                    !cachedItems.Any(i => string.Equals(i.FilePath, outPath, StringComparison.OrdinalIgnoreCase)))
                {
                    var srcItem = cachedItems.FirstOrDefault(i => string.Equals(i.FilePath, sourcePath, StringComparison.OrdinalIgnoreCase))
                                  ?? cachedItems.FirstOrDefault(i => Utility.AvCodeRegex.IsMatch(Path.GetFileNameWithoutExtension(outPath)) &&
                                      string.Equals(i.Code ?? "", Utility.AvCodeRegex.Match(Path.GetFileNameWithoutExtension(outPath)).Value, StringComparison.OrdinalIgnoreCase));
                    var code = Utility.AvCodeRegex.Match(Path.GetFileNameWithoutExtension(outPath)).Value.ToUpperInvariant();
                    cachedItems.Add(new PlayTabFileItem
                    {
                        FilePath = outPath,
                        Code = string.IsNullOrEmpty(code) ? (srcItem?.Code ?? "") : code,
                        Title = srcItem?.Title ?? Path.GetFileNameWithoutExtension(outPath),
                        Actors = srcItem?.Actors,
                        Director = srcItem?.Director,
                        Publisher = srcItem?.Publisher,
                        CoverImage = srcItem?.CoverImage,
                        Genres = srcItem?.Genres
                    });
                    await redis.SetASync(FileManager.PlayTabFileItemsRedisKey, Newtonsoft.Json.JsonConvert.SerializeObject(cachedItems), 60 * 60 * 24);
                }
                var cachedFiles = await redis.GetASync<List<MyFileInfoWin>>(FileManager.PlayTabFilesRedisKey);
                if (cachedFiles != null && cachedFiles.Count > 0 &&
                    !cachedFiles.Any(f => string.Equals(f.FullName, outPath, StringComparison.OrdinalIgnoreCase)))
                {
                    var fi = new FileInfo(outPath);
                    if (fi.Exists)
                    {
                        cachedFiles.Add(MyFileInfoWin.FromFileInfo(fi));
                        await redis.SetASync(FileManager.PlayTabFilesRedisKey, Newtonsoft.Json.JsonConvert.SerializeObject(cachedFiles), 60 * 60);
                    }
                }
            }
            catch { /* 增量缓存更新失败时下次加载仍可重建 */ }
        });
    }

    /// <summary>删除文件后直接从卡片库/视频扫描缓存移除对应条目，不做全量清空。</summary>
    public static void NotifyFilesRemoved(IEnumerable<string> paths)
    {
        var list = (paths ?? Enumerable.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return;
        var set = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        _ = Task.Run(async () =>
        {
            try
            {
                var scanner = AvPlayerService.CurrentScanner;
                if (scanner != null) foreach (var p in list) scanner.RemoveFile(p);
                var redis = new RedisClient();
                var cachedItems = await redis.GetASync<List<PlayTabFileItem>>(FileManager.PlayTabFileItemsRedisKey);
                if (cachedItems != null && cachedItems.Count > 0)
                {
                    var before = cachedItems.Count;
                    cachedItems.RemoveAll(i => set.Contains(i.FilePath));
                    if (cachedItems.Count != before)
                        await redis.SetASync(FileManager.PlayTabFileItemsRedisKey, Newtonsoft.Json.JsonConvert.SerializeObject(cachedItems), 60 * 60 * 24);
                }
                var cachedFiles = await redis.GetASync<List<MyFileInfoWin>>(FileManager.PlayTabFilesRedisKey);
                if (cachedFiles != null && cachedFiles.Count > 0)
                {
                    var before = cachedFiles.Count;
                    cachedFiles.RemoveAll(f => set.Contains(f.FullName));
                    if (cachedFiles.Count != before)
                        await redis.SetASync(FileManager.PlayTabFilesRedisKey, Newtonsoft.Json.JsonConvert.SerializeObject(cachedFiles), 60 * 60);
                }
            }
            catch { /* ignore */ }
        });
    }

    public static void NotifyServer(string reason)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300);
                try
                {
                    var redis = new RedisClient();
                    await redis.DelASync(FileManager.PlayTabFilesRedisKey);
                    await redis.DelASync(FileManager.PlayTabFileItemsRedisKey);
                }
                catch { /* Redis 不可用不影响文件操作 */ }

                try
                {
                    var scanner = AvPlayerService.CurrentScanner;
                    if (scanner != null) await scanner.ScanAsync();
                }
                catch { /* 扫描失败忽略 */ }

                try
                {
                    var sync = JavLibraryServices.GetService<AvFileSyncService>();
                    if (sync != null)
                        await sync.ScanSourceAsync(AvFileSources.Everything, reason ?? "文件变更", CancellationToken.None);
                }
                catch { /* 索引同步失败忽略 */ }
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        });
    }
}
