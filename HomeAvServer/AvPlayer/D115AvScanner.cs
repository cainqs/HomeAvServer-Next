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
        // 两个数据源都属于 source=115 的完整快照：任一失败都必须让整次扫描失败，
        // 否则仅用 AV 文件夹更新会把上次缓存里的云下载条目误删。
        var cloud = await svc.ScanOfflineTasksAsync(progress, ct);
        files.AddRange(cloud);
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
