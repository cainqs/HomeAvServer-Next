using System.Collections.Concurrent;

namespace JavLibraryCrawler.Services;

/// <summary>
/// 按任务 ID 保存最近日志的内存环形缓冲（每任务最多 KeepPerTask 条）。
/// CrawlService 在关键节点写入；GET /api/tasks/{id}/logs 读取，供爬虫列表页弹窗查看。
/// 服务重启即清空——只用于查看近期任务的实时进度，不替代落盘的 app.log。
/// </summary>
public static class CrawlTaskLog
{
    public const int KeepPerTask = 500;

    private static readonly ConcurrentDictionary<int, ConcurrentQueue<string>> _logs = new();

    /// <summary>追加一条带时间戳的日志到指定任务。</summary>
    public static void Add(int taskId, string message)
    {
        var queue = _logs.GetOrAdd(taskId, _ => new ConcurrentQueue<string>());
        queue.Enqueue($"[{DateTime.Now:HH:mm:ss}] {message}");
        while (queue.Count > KeepPerTask)
        {
            queue.TryDequeue(out _);
        }
    }

    /// <summary>读取指定任务的全部缓冲日志（旧→新）。</summary>
    public static IReadOnlyList<string> Get(int taskId)
        => _logs.TryGetValue(taskId, out var queue) ? queue.ToArray() : Array.Empty<string>();
}
