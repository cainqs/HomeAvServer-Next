using HomeAvServer.AvPlayer;
using JavLibraryCrawler;
using JavLibraryCrawler.Services;
using Managers.Settings;
using JavLibraryCrawler;
using System.Runtime.InteropServices;

namespace HomeAvServerHeadless;

internal static class Program
{
    private static AvPlayerService? _avPlayer;
    private static ManagementService? _management;
    private static JellyfinService? _jellyfin;

    private static async Task<int> Main(string[] args)
    {
        // 桌面客户端本机文件服务模式：只读写/扫描客户端本机文件，独立配置，不启动数据库/Redis/门户
        if (args.Any(a => string.Equals(a, "--client-files", StringComparison.OrdinalIgnoreCase)))
        {
            return await ClientFilesHost.RunAsync(args);
        }

        // 定时备份模式（launchd 每周日 21:00 调用）：不启动任何服务，导出全库后退出
        if (args.Any(a => string.Equals(a, "--db-backup", StringComparison.OrdinalIgnoreCase)))
        {
            return await RunDbBackupAsync(args);
        }

        // 数据导入模式：从备份 zip 恢复全库后退出（不启动服务）
        if (args.Any(a => string.Equals(a, "--db-restore", StringComparison.OrdinalIgnoreCase)))
        {
            return await RunDbRestoreAsync(args);
        }

        // 单实例锁：已运行时给出提示后退出（端口被占用时服务启动也会失败并继续）
        using var mutex = new Mutex(true, "HomeAvServerHeadless_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Console.WriteLine("HomeAvServerHeadless 已在运行。");
            return 0;
        }

        var configDir = ResolveConfigDir(args);
        Environment.SetEnvironmentVariable("HOMEAV_CONFIG_DIR", configDir);
        AppConfig.Initialize(configDir);
        RuntimeConfigStore.Load(configDir); // 运行时配置覆盖 appsettings（不随部署覆盖）
        ExpandTildePaths();
        DriveConfigStore.Load();
        ApplyLocalDataServices();

        // 统一端口：门户 + Management API + AvPlayer(/av) 共用一个 Kestrel 端口（Portal:Port）
        ManagementSetting.Port = PortalSetting.Port;
        ManagementSetting.Host = PortalSetting.Host;
        AvPlayerSetting.Port = PortalSetting.Port;

        InitializeAvPlayer();
        StartManagement();
        StartJellyfin();

        Console.WriteLine($"Web 应用:      http://localhost:{PortalSetting.Port}  (门户 + 管理 API + /av AvPlayer)");
        if (JellyfinSetting.Enabled)
            Console.WriteLine($"Jellyfin:      http://localhost:{JellyfinSetting.Port}/  (用户名密码, 仅局域网)");
        Console.WriteLine("按 Ctrl+C 退出。");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        using var sigTerm = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                cts.Cancel();
            });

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

            var configDir = ResolveConfigDir(args);
            Environment.SetEnvironmentVariable("HOMEAV_CONFIG_DIR", configDir);
            AppConfig.Initialize(configDir);
            RuntimeConfigStore.Load(configDir);
            ApplyLocalDataServices();

            if (string.IsNullOrWhiteSpace(CrawlerSetting.DbHost) || string.IsNullOrWhiteSpace(CrawlerSetting.DbConnectionString))
            {
                Console.Error.WriteLine("[db-backup] 数据库未配置（Crawler:DbHost 为空），放弃备份");
                return 1;
            }

            var dir = string.IsNullOrWhiteSpace(outDir)
                ? DbBackupService.DefaultOutputDir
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

    /// <summary>
    /// 全库恢复 CLI：--db-restore &lt;备份.zip&gt; [--replace] [--config-dir 目录]
    /// 目标库为空（无行）时直接导入；已有数据时必须显式 --replace（会重置 public schema）。
    /// </summary>
    private static async Task<int> RunDbRestoreAsync(string[] args)
    {
        try
        {
            string? zipPath = null;
            bool replace = false;
            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (string.Equals(a, "--replace", StringComparison.OrdinalIgnoreCase))
                {
                    replace = true;
                }
                else if (string.Equals(a, "--db-restore", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length
                         && !args[i + 1].StartsWith("--"))
                {
                    zipPath = args[++i];
                }
                else if (!a.StartsWith("--") && zipPath == null)
                {
                    zipPath = a;
                }
            }

            if (string.IsNullOrWhiteSpace(zipPath))
            {
                Console.Error.WriteLine("用法: HomeAvServerHeadless --db-restore <备份.zip> [--replace] [--config-dir 目录]");
                return 1;
            }
            if (!File.Exists(zipPath))
            {
                Console.Error.WriteLine($"[db-restore] 备份文件不存在: {zipPath}");
                return 1;
            }

            var configDir = ResolveConfigDir(args);
            Environment.SetEnvironmentVariable("HOMEAV_CONFIG_DIR", configDir);
            AppConfig.Initialize(configDir);
            RuntimeConfigStore.Load(configDir);
            ApplyLocalDataServices();

            if (string.IsNullOrWhiteSpace(CrawlerSetting.DbHost) || string.IsNullOrWhiteSpace(CrawlerSetting.DbConnectionString))
            {
                Console.Error.WriteLine("[db-restore] 数据库未配置（Crawler:DbHost 为空），放弃导入");
                return 1;
            }

            void Log(string msg) => Console.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}");
            Log($"启动全库导入：{zipPath} → {CrawlerSetting.DbHost}:{CrawlerSetting.DbPort}/{CrawlerSetting.DbDatabase}（replace={replace}）");
            var result = await DbRestoreService.RunAsync(
                CrawlerSetting.DbConnectionString,
                CrawlerSetting.DbDatabase,
                zipPath,
                replace,
                Log);
            Log($"导入完成：{result.CopyBlocks} 个数据块 / {result.TotalRows} 行，耗时 {result.ElapsedMs} ms");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [db-restore] 导入失败：{ex.Message}");
            return 1;
        }
    }

    /// <summary>配置目录解析顺序：环境变量 HOMEAV_CONFIG_DIR &gt; 参数 --config-dir &gt; 程序目录。</summary>
    private static string ResolveConfigDir(string[] args)
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--config-dir", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return Path.GetFullPath(args[i + 1]);
            }
        }
        return AppContext.BaseDirectory;
    }

    private static void InitializeAvPlayer()
    {
        try
        {
            _avPlayer = new AvPlayerService();
            _avPlayer.InitializeScannerAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"AvPlayer 扫描器初始化失败: {ex.Message}");
        }
    }

    private static void StartManagement()
    {
        try
        {
            _management = new ManagementService();
            if (_avPlayer != null) _management.AttachAvPlayer(_avPlayer);
            _management.StartAsync().GetAwaiter().GetResult();
            _avPlayer?.StartScanTimer();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Web 服务启动失败: {ex.Message}");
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
        if (_management != null)
        {
            try { await _management.StopAsync(); }
            catch (Exception ex) { Console.WriteLine($"Web 服务停止异常: {ex.Message}"); }
            _management.Dispose();
        }

        if (_avPlayer != null)
        {
            try { _avPlayer.StopScanTimer(); }
            catch (Exception ex) { Console.WriteLine($"AvPlayer 停止异常: {ex.Message}"); }
            _avPlayer.Dispose();
        }

        if (_jellyfin != null)
        {
            try { await _jellyfin.StopAsync(); }
            catch (Exception ex) { Console.WriteLine($"Jellyfin 停止异常: {ex.Message}"); }
            _jellyfin.Dispose();
        }
    }

    /// <summary>强制本应用只使用自带本机 PostgreSQL / Redis（忽略 appsettings/runtime-config 里的外部地址）。</summary>
    private static void ApplyLocalDataServices()
    {
        int EnvInt(string name, int def) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : def;
        var pgPort = EnvInt("HOMEAV_PG_PORT", 9097);
        var redisPort = EnvInt("HOMEAV_REDIS_PORT", 9098);
        CrawlerSetting.DbHost = "127.0.0.1";
        CrawlerSetting.DbPort = pgPort;
        CrawlerSetting.DbUsername = Environment.GetEnvironmentVariable("HOMEAV_PG_USER") ?? "homeav";
        CrawlerSetting.DbPassword = Environment.GetEnvironmentVariable("HOMEAV_PG_PASSWORD") ?? "";
        CrawlerSetting.DbDatabase = Environment.GetEnvironmentVariable("HOMEAV_PG_DATABASE") ?? "javlibrary";
        var redis = $"127.0.0.1:{redisPort}";
        CrawlerSetting.RedisConnection = redis;
        RedisSetting.ConnectionString = redis;
        Console.WriteLine($"数据服务（本机内置）：PostgreSQL 127.0.0.1:{pgPort}/{CrawlerSetting.DbDatabase}，Redis {redis}");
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
