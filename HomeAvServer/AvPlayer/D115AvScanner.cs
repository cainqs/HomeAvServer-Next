using JavLibraryCrawler.Services;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 115 网盘的 AV 文件扫描器实现：交给 <see cref="AvFileSyncService"/> 在启动时和每 2 小时扫描
/// 根目录 av 文件夹下的所有视频文件，写入 Redis avfiles 索引（source=115）。
/// </summary>
public sealed class D115AvScanner : ICloudAvScanner
{
    public string SourceName => AvFileSources.D115;

    public async Task<List<CloudAvFile>> ScanAsync(Action<string>? progress, CancellationToken ct)
    {
        var svc = new D115Service();
        var files = await svc.ScanRootFolderAsync("av", progress, ct);
        // 同时纳入 115 云下载（离线任务）列表中的视频，避免只比对 AV 文件夹而漏掉云下载里的文件；
        // 云下载接口单独失败时不让 AV 文件夹索引整体作废（保留上一次成功索引，下次再补）。
        try
        {
            var cloud = await svc.ScanOfflineTasksAsync(progress, ct);
            files.AddRange(cloud);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            progress?.Invoke($"115 云下载任务扫描失败，本次仅使用 AV 文件夹索引：{ex.Message}");
        }
        return files
            .Select(f => new CloudAvFile
            {
                Id = f.Id,
                FileName = f.FileName,
                FileSize = f.FileSize,
                FolderPath = f.FolderPath
            })
            .ToList();
    }
}
