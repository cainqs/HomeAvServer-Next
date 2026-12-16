namespace JavLibraryCrawler.Services;

/// <summary>
/// 云盘 AV 文件扫描器（由宿主注册实现，如 115 网盘）。扫描失败/不可用时直接抛异常，
/// 由 <see cref="AvFileSyncService"/> 捕获并保留 Redis 里已有的旧数据。
/// </summary>
public interface ICloudAvScanner
{
    /// <summary>来源标识，与 Redis 索引的 source 一致（如 "115"）。</summary>
    string SourceName { get; }

    /// <summary>扫描云盘内所有 AV 文件（返回原始文件列表；番号提取由同步服务统一做）。</summary>
    Task<List<CloudAvFile>> ScanAsync(Action<string>? progress, CancellationToken ct);
}

/// <summary>云盘扫描得到的一个原始文件。</summary>
public class CloudAvFile
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public long FileSize { get; set; }
    public string FolderPath { get; set; } = "";
}
