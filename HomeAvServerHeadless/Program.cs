using HomeAvServer.AvPlayer;
using JavLibraryCrawler;
using JavLibraryCrawler.Services;
using Managers.Settings;

namespace HomeAvServerHeadless;

internal static class Program
{
    private static AvPlayerService? _avPlayer;
    private static ManagementService? _management;
    private static PortalService? _portal;
    private static JellyfinService? _jellyfin;

    private static async Task<int> Main(string[] args)
    {
        // 定时备份模式（launchd 每周日 21:00 调用）：不启动任何服务，导出全库后退出
        if (args.Any(a => string.Equals(a, "--db-backup", StringComparison.OrdinalIgnoreCase)))
        {
            return await RunDbBackupAsync(args);
        }

        // 单实例锁：已运行时给出提示后退出（端口被占用时服务启动也会失败并继续）
        using var mutex = new Mutex(true, "HomeAvServerHeadless_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Console.WriteLine("HomeAvServerHeadless 已在运行。");
            return 0;
        }

        AppConfig.Initialize(AppContext.BaseDirectory);
        RuntimeConfigStore.Load(AppContext.BaseDirectory); // 运行时配置覆盖 appsettings（不随部署覆盖）
        ExpandTildePaths();
        DriveConfigStore.Load();

        StartAvPlayer();
        StartManagement();
        StartPortal();
        StartJellyfin();

        Console.WriteLine($"Portal:       http://localhost:{PortalSetting.Port}");
        Console.WriteLine($"Management UI: http://localhost:{ManagementSetting.Port}");
        Console.WriteLine($"AvPlayer:      http://localhost:{AvPlayerSetting.Port}");
        if (JellyfinSetting.Enabled)
            Console.WriteLine($"Jellyfin:      http://localhost:{JellyfinSetting.Port}/  (用户名密码, 仅局域网)");
        Console.WriteLine("按 Ctrl+C 退出。");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // 正常退出路径
        }

        Console.WriteLine("正在关闭服务...");
        await ShutdownAsync();
        return 0;
    }

    /// <summary>
    /// 全库备份 CLI：--db-backup [--out 目录] [--keep N]
    /// 默认输出到 ~/HomeAvServer/Backups，保留最近 8 份。
    /// </summary>
    private static async Task<int> RunDbBackupAsync(string[] args)
    {
        try
        {
            string? outDir = null;
            int keep = 8;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    outDir = args[++i];
                }
                else if (string.Equals(args[i], "--keep", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length
                         && int.TryParse(args[i + 1], out var k))
                {
                    keep = k;
                    i++;
                }
            }

            AppConfig.Initialize(AppContext.BaseDirectory);
            RuntimeConfigStore.Load(AppContext.BaseDirectory);

            if (string.IsNullOrWhiteSpace(CrawlerSetting.DbHost) || string.IsNullOrWhiteSpace(CrawlerSetting.DbConnectionString))
            {
                Console.Error.WriteLine("[db-backup] 数据库未配置（Crawler:DbHost 为空），放弃备份");
                return 1;
            }

            var dir = string.IsNullOrWhiteSpace(outDir)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "HomeAvServer", "Backups")
                : outDir;

            void Log(string msg) => Console.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}");
            Log($"启动全库备份（database={CrawlerSetting.DbDatabase}, 保留 {keep} 份, 目标目录 {dir}）");

            var result = await DbBackupService.RunAsync(
                CrawlerSetting.DbConnectionString,
                CrawlerSetting.DbDatabase,
                dir,
                keep,
                Log);
            Log($"备份完成：{result.FilePath}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [db-backup] 备份失败：{ex}");
            return 1;
        }
    }

    private static void StartAvPlayer()
    {
        try
        {
            _avPlayer = new AvPlayerService();
            _avPlayer.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"AvPlayer 服务启动失败: {ex.Message}");
        }
    }

    private static void StartManagement()
    {
        try
        {
            _management = new ManagementService();
            _management.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Management 服务启动失败: {ex.Message}");
        }
    }

    private static void StartPortal()
    {
        try
        {
            _portal = new PortalService();
            _portal.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Portal 服务启动失败: {ex.Message}");
        }
    }

    private static void StartJellyfin()
    {
        try
        {
            _jellyfin = new JellyfinService();
            JellyfinService.Current = _jellyfin;
            _jellyfin.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Jellyfin 服务启动失败: {ex.Message}");
        }
    }

    private static async Task ShutdownAsync()
    {
        if (_avPlayer != null)
        {
            try { await _avPlayer.StopAsync(); }
            catch (Exception ex) { Console.WriteLine($"AvPlayer 停止异常: {ex.Message}"); }
            _avPlayer.Dispose();
        }

        if (_management != null)
        {
            try { await _management.StopAsync(); }
            catch (Exception ex) { Console.WriteLine($"Management 停止异常: {ex.Message}"); }
            _management.Dispose();
        }

        if (_portal != null)
        {
            try { await _portal.StopAsync(); }
            catch (Exception ex) { Console.WriteLine($"Portal 停止异常: {ex.Message}"); }
            _portal.Dispose();
        }

        if (_jellyfin != null)
        {
            try { await _jellyfin.StopAsync(); }
            catch (Exception ex) { Console.WriteLine($"Jellyfin 停止异常: {ex.Message}"); }
            _jellyfin.Dispose();
        }
    }

    // 将配置中以 ~ 开头的路径展开为用户主目录（appsettings.json 用 ~/setting/... 的跨平台友好写法）
    private static void ExpandTildePaths()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        FolderSetting.FfmpegLocation = Expand(FolderSetting.FfmpegLocation, home);
        FolderSetting.ThumbnailLocation = Expand(FolderSetting.ThumbnailLocation, home);
        FolderSetting.MergeFile = Expand(FolderSetting.MergeFile, home);
        FolderSetting.PotPlayerPlayListLocation = Expand(FolderSetting.PotPlayerPlayListLocation, home);
    }

    private static string Expand(string path, string home)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith("~/"))
        {
            return Path.Combine(home, path.Substring(2));
        }
        return path;
    }
}
