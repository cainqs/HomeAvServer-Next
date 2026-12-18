using JavLibraryCrawler;
using JavLibraryCrawler.Services;
using Managers;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 文件变更（移动/删除/重命名/清理/补封面/字幕生成等）后的服务端缓存清理：
/// 清除卡片库 Redis 缓存、刷新 AvPlayer 视频扫描缓存并触发本地文件索引重扫。
/// 采用后台去抖执行，不阻塞文件操作响应。
/// </summary>
public static class FileCacheInvalidator
{
    private static int _running;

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
