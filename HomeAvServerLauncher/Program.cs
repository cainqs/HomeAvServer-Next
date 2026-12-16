using System.Text;

namespace HomeAvServerLauncher;

internal static class Program
{
    private const string Version = "0.1.0";

    private sealed class Options
    {
        public string? Mode;
        public string? ServerUrl;
        public string? DataDir;
        public string? Engine;
        public string? PgBin;
        public string? RedisBin;
        public int? PortalPort;
        public int? ManagementPort;
        public int? AvPlayerPort;
        public int? PostgresPort;
        public int? RedisPort;
        public bool NoOpen;
        public bool NoManagedDb;
        public bool NoManagedRedis;
        public bool Help;
    }

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Options opts;
        try
        {
            opts = ParseArgs(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"参数错误：{ex.Message}");
            PrintHelp();
            return 2;
        }

        if (opts.Help)
        {
            PrintHelp();
            return 0;
        }

        try
        {
            var dataDir = opts.DataDir
                          ?? Environment.GetEnvironmentVariable("HOMEAV_DATA_DIR")
                          ?? LauncherConfigStore.DefaultDataDir();
            dataDir = ExpandPath(dataDir);

            var config = LauncherConfigStore.Load(dataDir, out var existed);

            // 应用命令行覆盖
            if (!string.IsNullOrWhiteSpace(opts.Mode)) config.Mode = opts.Mode!.Trim().ToLowerInvariant();
            if (opts.ServerUrl != null) config.ServerUrl = opts.ServerUrl;
            if (string.IsNullOrWhiteSpace(opts.Mode) && opts.ServerUrl != null) config.Mode = "client";
            if (opts.NoOpen) config.OpenBrowser = false;
            if (!string.IsNullOrWhiteSpace(opts.Engine)) config.EnginePath = ExpandPath(opts.Engine!);
            if (!string.IsNullOrWhiteSpace(opts.PgBin)) { config.Postgres.BinDir = ExpandPath(opts.PgBin!); config.Postgres.Mode = "managed"; }
            if (!string.IsNullOrWhiteSpace(opts.RedisBin)) { config.Redis.BinDir = ExpandPath(opts.RedisBin!); config.Redis.Mode = "managed"; }
            if (opts.NoManagedDb) config.Postgres.Mode = "external";
            if (opts.NoManagedRedis) config.Redis.Mode = "external";
            if (opts.PortalPort.HasValue) config.PortalPort = opts.PortalPort.Value;
            if (opts.ManagementPort.HasValue) config.ManagementPort = opts.ManagementPort.Value;
            if (opts.AvPlayerPort.HasValue) config.AvPlayerPort = opts.AvPlayerPort.Value;
            if (opts.PostgresPort.HasValue) config.Postgres.Port = opts.PostgresPort.Value;
            if (opts.RedisPort.HasValue) config.Redis.Port = opts.RedisPort.Value;
            config.DataDir = dataDir;

            if (config.Mode != "server" && config.Mode != "client")
                throw new InvalidOperationException($"未知模式：{config.Mode}（支持 server / client）");

            // 首次运行（无配置且未显式指定模式）→ 交互式选择
            if (!existed && string.IsNullOrWhiteSpace(opts.Mode) && opts.ServerUrl == null)
            {
                if (!Console.IsInputRedirected)
                {
                    ChooseModeInteractive(config);
                }
                else
                {
                    config.Mode = "server";
                }
            }

            if (config.Mode == "client")
            {
                return RunClient(config);
            }

            LauncherConfigStore.Save(config);
            var supervisor = new ServerSupervisor(config, dataDir);
            return await supervisor.RunAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[launcher] 错误：{ex.Message}");
            return 1;
        }
    }

    private static int RunClient(LauncherConfig config)
    {
        var url = (config.ServerUrl ?? "").Trim();
        if (url.Length == 0)
        {
            if (Console.IsInputRedirected)
            {
                Console.Error.WriteLine("[launcher] client 模式需要 --server-url，例如 --server-url http://<ENGINE_HOST>:3000");
                return 2;
            }
            Console.Write("请输入外部服务器地址（如 http://<ENGINE_HOST>:3000）：");
            url = (Console.ReadLine() ?? "").Trim();
        }
        if (url.Length == 0)
        {
            Console.Error.WriteLine("[launcher] 未提供服务器地址");
            return 2;
        }
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "http://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            Console.Error.WriteLine($"[launcher] 无效的服务器地址：{url}");
            return 2;
        }
        config.Mode = "client";
        config.ServerUrl = url.TrimEnd('/');
        LauncherConfigStore.Save(config);
        Console.WriteLine($"HomeAvServer 客户端模式 → {config.ServerUrl}");
        Console.WriteLine($"配置文件：{LauncherConfigStore.ConfigPath(config.DataDir)}（切回本机服务：--mode server）");
        if (config.OpenBrowser)
            ProcessHelpers.OpenBrowser(config.ServerUrl);
        return 0;
    }

    private static void ChooseModeInteractive(LauncherConfig config)
    {
        Console.WriteLine("==========================================");
        Console.WriteLine(" HomeAvServer 启动器（首次运行）");
        Console.WriteLine("==========================================");
        Console.WriteLine(" 1) 本机运行服务（推荐：自动启动引擎与内置数据库/缓存）");
        Console.WriteLine(" 2) 连接外部服务器（只作为客户端，打开远端门户）");
        Console.Write("请选择 [1/2]（默认 1）：");
        var choice = (Console.ReadLine() ?? "").Trim();
        if (choice == "2")
        {
            Console.Write("请输入外部服务器地址（如 http://<ENGINE_HOST>:3000）：");
            config.Mode = "client";
            config.ServerUrl = (Console.ReadLine() ?? "").Trim();
        }
        else
        {
            config.Mode = "server";
        }
    }

    private static string ExpandPath(string path)
    {
        path = path.Trim();
        if (path == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/")) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        return Path.GetFullPath(path);
    }

    private static Options ParseArgs(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Next()
            {
                if (i + 1 >= args.Length) throw new InvalidOperationException($"参数 {a} 缺少取值");
                return args[++i];
            }
            switch (a.ToLowerInvariant())
            {
                case "-h":
                case "--help":
                case "help":
                    o.Help = true;
                    break;
                case "--mode":
                    o.Mode = Next();
                    break;
                case "--server-url":
                    o.ServerUrl = Next();
                    break;
                case "--data-dir":
                    o.DataDir = Next();
                    break;
                case "--engine":
                    o.Engine = Next();
                    break;
                case "--pg-bin":
                    o.PgBin = Next();
                    break;
                case "--redis-bin":
                    o.RedisBin = Next();
                    break;
                case "--portal-port":
                    o.PortalPort = int.Parse(Next());
                    break;
                case "--management-port":
                    o.ManagementPort = int.Parse(Next());
                    break;
                case "--avplayer-port":
                    o.AvPlayerPort = int.Parse(Next());
                    break;
                case "--postgres-port":
                    o.PostgresPort = int.Parse(Next());
                    break;
                case "--redis-port":
                    o.RedisPort = int.Parse(Next());
                    break;
                case "--no-open":
                    o.NoOpen = true;
                    break;
                case "--no-managed-db":
                    o.NoManagedDb = true;
                    break;
                case "--no-managed-redis":
                    o.NoManagedRedis = true;
                    break;
                case "--version":
                    Console.WriteLine($"HomeAvServerLauncher {Version}");
                    o.Help = true;
                    break;
                default:
                    throw new InvalidOperationException($"未知参数：{a}");
            }
        }
        return o;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($$"""
HomeAvServerLauncher {{Version}} — 单机启动器（本机运行服务 / 连接外部服务器）

用法:
  HomeAvServerLauncher [选项]

模式:
  --mode server                本机运行服务（默认）；自动拉起 PostgreSQL / Redis / Headless 引擎
  --mode client                连接外部服务器
  --server-url <url>           外部服务器门户地址，例如 http://<ENGINE_HOST>:3000（隐含 client）
  --data-dir <dir>             数据目录（默认 macOS: ~/Library/Application Support/HomeAvServer；
                               Windows: %LOCALAPPDATA%\HomeAvServer；Linux: ~/.local/share/HomeAvServer）

本机服务选项:
  --engine <path>              HomeAvServerHeadless 可执行文件或 .dll（默认在安装目录 engine/ 下查找）
  --pg-bin <dir>               便携版 PostgreSQL bin 目录（含 initdb/postgres/pg_ctl/psql）
  --redis-bin <dir>            便携版 Redis/Valkey bin 目录（含 redis-server 或 valkey-server）
  --no-managed-db              不拉起本机 PostgreSQL（使用 config/appsettings.json 中的外部数据库）
  --no-managed-redis           不拉起本机 Redis（使用 config/appsettings.json 中的外部 Redis）
  --portal-port <n>            门户端口（默认 3000）
  --management-port <n>        管理 API 端口（默认 3200）
  --avplayer-port <n>          AvPlayer 端口（默认 3100）
  --postgres-port <n>          本机 PostgreSQL 端口（默认 9097）
  --redis-port <n>             本机 Redis 端口（默认 9098）
  --no-open                    不自动打开浏览器

  -h, --help                   显示帮助
  --version                    显示版本

数据目录布局:
  launcher.json                启动器配置（模式、端口、数据服务设置）
  config/appsettings.json      引擎配置（首次生成，之后可手动或通过 Web 修改）
  config/drives-config.json    驱动器/视频目录配置（可在门户「驱动器」页编辑）
  data/postgres|redis          内置数据服务的数据目录
  logs/                        各子进程与 launcher 日志
  backups/ uploads/ ...        备份与临时文件

首次启动后，打开门户进入「初始化向导」可在数据库为空时导入备份 zip；
也可以运行 `HomeAvServerHeadless --db-restore <备份.zip> --config-dir <数据目录>/config`。
""");
    }
}
