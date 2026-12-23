using System.Diagnostics;

namespace JavLibraryCrawler.Services;

/// <summary>
/// 当前 HomeAvServer 引擎进程的资源占用采样（CPU / 内存 / 线程 / 运行时长）。
/// 仪表盘每 3 秒轮询一次；CPU 百分比按两次采样的 TotalProcessorTime 差值计算（占整机所有核心的比例）。
/// </summary>
public static class AppResourceMonitor
{
    private const int MaxHistory = 60;
    private static readonly object Gate = new();
    private static readonly Process Proc = Process.GetCurrentProcess();
    private static readonly DateTime StartedAtUtc = ResolveStartTimeUtc();
    private static readonly Queue<Point> History = new();

    private static DateTime _lastAtUtc = DateTime.MinValue;
    private static TimeSpan _lastCpu = TimeSpan.Zero;
    private static double _lastCpuPercent;

    private readonly record struct Point(long At, double CpuPercent, long WorkingSetBytes);

    private static DateTime ResolveStartTimeUtc()
    {
        try
        {
            return Proc.StartTime.ToUniversalTime();
        }
        catch
        {
            return DateTime.UtcNow;
        }
    }

    public static object Sample()
    {
        lock (Gate)
        {
            try { Proc.Refresh(); } catch { }

            var now = DateTime.UtcNow;
            var cpuPercent = _lastCpuPercent;

            TimeSpan cpuNow;
            try { cpuNow = Proc.TotalProcessorTime; }
            catch { cpuNow = _lastCpu; }

            var elapsed = (now - _lastAtUtc).TotalSeconds;
            // 至少间隔 250ms 才计算一次 CPU 增量，避免前端并发请求产生无意义抖动
            if (_lastAtUtc == DateTime.MinValue || elapsed >= 0.25)
            {
                if (_lastAtUtc != DateTime.MinValue && elapsed > 0)
                {
                    var deltaCpu = (cpuNow - _lastCpu).TotalSeconds;
                    var cores = Math.Max(1, Environment.ProcessorCount);
                    cpuPercent = Math.Clamp(deltaCpu / (elapsed * cores) * 100.0, 0, 100);
                    _lastCpuPercent = cpuPercent;
                }
                _lastAtUtc = now;
                _lastCpu = cpuNow;
            }

            long workingSet = 0, privateBytes = 0, peakWorkingSet = 0;
            try { workingSet = Proc.WorkingSet64; } catch { }
            try { privateBytes = Proc.PrivateMemorySize64; } catch { }
            try { peakWorkingSet = Proc.PeakWorkingSet64; } catch { }
            var managedHeap = GC.GetTotalMemory(false);
            long totalMemory = 0;
            try { totalMemory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; } catch { }
            var memoryPercent = totalMemory > 0 ? workingSet / (double)totalMemory * 100.0 : 0;

            var threads = 0;
            try { threads = Proc.Threads.Count; } catch { }

            History.Enqueue(new Point(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Math.Round(cpuPercent, 1), workingSet));
            while (History.Count > MaxHistory) History.Dequeue();

            var history = History.Select(h => new
            {
                at = h.At,
                cpuPercent = h.CpuPercent,
                workingSetBytes = h.WorkingSetBytes
            }).ToArray();

            return new
            {
                pid = Proc.Id,
                name = Proc.ProcessName,
                cpuPercent = Math.Round(cpuPercent, 1),
                cpuCores = Environment.ProcessorCount,
                workingSetBytes = workingSet,
                peakWorkingSetBytes = peakWorkingSet,
                privateBytes,
                managedHeapBytes = managedHeap,
                memoryTotalBytes = totalMemory,
                memoryPercent = Math.Round(memoryPercent, 1),
                threads,
                uptimeSeconds = (long)Math.Max(0, (now - StartedAtUtc).TotalSeconds),
                sampledAt = now.ToString("o"),
                history
            };
        }
    }
}
