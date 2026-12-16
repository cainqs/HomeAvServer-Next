namespace JavLibraryCrawler.Services;

/// <summary>
/// 全局注册表：跟踪正在运行的爬取任务及其 CancellationToken。
/// 让 stop endpoint 能在不直接持有任务引用的前提下把信号投递给目标协程。
/// </summary>
public static class CrawlCancellationService
{
    private static readonly Dictionary<int, CancellationTokenSource> _tokens = new();
    private static readonly object _lock = new();

    /// <summary>
    /// 注册一个新任务，返回它对应的 CancellationToken。
    /// 必须在 Task.Run 协程里第一时间调用，捕获到的 token 透传到 RunCrawlAsync。
    /// </summary>
    public static CancellationToken Register(int taskId)
    {
        lock (_lock)
        {
            var cts = new CancellationTokenSource();
            _tokens[taskId] = cts;
            return cts.Token;
        }
    }

    /// <summary>
    /// 给指定任务发停止信号。返回 true 表示任务在跑（信号已发），false 表示找不到（已结束或不存在）。
    /// </summary>
    public static bool Cancel(int taskId)
    {
        lock (_lock)
        {
            if (_tokens.TryGetValue(taskId, out var cts))
            {
                cts.Cancel();
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 任务自然结束（或失败）后清理注册表。必须调用，否则 CancellationTokenSource 泄漏。
    /// </summary>
    public static void Unregister(int taskId)
    {
        lock (_lock)
        {
            if (_tokens.Remove(taskId, out var cts))
            {
                cts.Dispose();
            }
        }
    }

    /// <summary>
    /// 是否有任何爬取任务在跑（token 表非空）。
    /// 用于 CrawlBackgroundService 判断是否该清理「卡住」任务：有活跃任务时不盲清。
    /// </summary>
    public static bool HasActive
    {
        get
        {
            lock (_lock)
            {
                return _tokens.Count > 0;
            }
        }
    }
}
