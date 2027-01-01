using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HomeAvServerLauncher;

/// <summary>
/// 本机服务模式监督器：按需拉起内置 PostgreSQL、Redis 与 Headless 引擎，等待健康后打开门户，
/// 退出时按 引擎 → Redis → PostgreSQL 顺序优雅停止子进程。
/// </summary>
public sealed class ServerSupervisor
{
    private readonly LauncherConfig _config;
    private readonly string _dataDir;
    private readonly string _configDir;
    private readonly string _logsDir;

    private Process? _postgres;
    private Process? _redis;
    private Process? _bark;
    private Process? _engine;
    private string? _pgBinDir;
    private string? _redisBinDir;
    private string _pgData = "";
    private string _redisData = "";
    private string _barkSig = "";
    private DateTime _launcherConfigMtime = DateTime.MinValue;

    public ServerSupervisor(LauncherConfig config, string dataDir)
    {
        _config = config;
        _dataDir = dataDir;
        _configDir = Path.Combine(dataDir, "config");
        _logsDir = Path.Combine(dataDir, "logs");
    }

    public async Task<int> RunAsync()
    {
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_configDir);
        Directory.CreateDirectory(_logsDir);
        LauncherLog.Initialize(_logsDir);
        LauncherLog.Info($"HomeAvServer 启动器（server 模式），数据目录：{_dataDir}");

        ConfigGenerator.EnsureConfig(_config, _dataDir, _configDir);

        using var exitCts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            LauncherLog.Info("收到退出信号，正在停止服务…");
            exitCts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        // SIGTERM（桌面壳/launchd 停止时）也走优雅停机，避免 PostgreSQL/Redis/引擎成为孤儿进程
        using var sigTerm = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                LauncherLog.Info("收到 SIGTERM，正在停止服务…");
                exitCts.Cancel();
            });

        // 桌面 WebView 壳通过 stdin 写入 quit/stop 请求优雅退出（跨平台，不依赖控制台信号）
        _ = Task.Run(async () =>
        {
            try
            {
                while (!exitCts.IsCancellationRequested)
                {
                    var line = await Console.In.ReadLineAsync();
                    if (line == null)
                    {
                        // 父进程（桌面壳）已退出/崩溃 → stdin 关闭，优雅停机，避免 PostgreSQL/Redis/引擎成为孤儿
                        LauncherLog.Info("stdin 已关闭（父进程退出），正在停止服务…");
                        exitCts.Cancel();
                        break;
                    }
                    var cmd = line.Trim().ToLowerInvariant();
                    if (cmd == "quit" || cmd == "stop" || cmd == "exit")
                    {
                        LauncherLog.Info("收到 quit 指令，正在停止服务…");
                        exitCts.Cancel();
                        break;
                    }
                }
            }
            catch { /* 忽略 stdin 异常 */ }
        });

        try
        {
            await StartPostgresAsync();
            await StartRedisAsync();
            await StartBarkAsync();
            _launcherConfigMtime = File.Exists(LauncherConfigStore.ConfigPath(_dataDir))
                ? File.GetLastWriteTimeUtc(LauncherConfigStore.ConfigPath(_dataDir))
                : DateTime.MinValue;
            await StartEngineAsync();

            var url = $"http://127.0.0.1:{_config.PortalPort}";
            LauncherLog.Info($"门户地址：{url}（按 Ctrl+C 停止服务）");
            if (_config.OpenBrowser)
                ProcessHelpers.OpenBrowser(url);

            while (!exitCts.IsCancellationRequested)
            {
                if (_engine != null && _engine.HasExited)
                {
                    LauncherLog.Error($"引擎进程已退出（exit code {_engine.ExitCode}），停止其余服务。日志：{Path.Combine(_logsDir, "engine.log")}");
                    return 1;
                }
                await CheckBarkConfigChangeAsync();
                await Task.Delay(500);
            }
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            sigTerm?.Dispose();
            await StopAllAsync();
        }
    }

    // ───────────────────────── PostgreSQL ─────────────────────────

    private async Task StartPostgresAsync()
    {
        // Next 强制使用本应用自带的本机 PostgreSQL（不再支持 external 外部数据库模式）
        var bin = ProcessHelpers.ResolveBinDir(
            _config.Postgres.BinDir,
            "HOMEAV_PG_BIN",
            new[] { "runtime/postgres/bin", "runtime/pgsql/bin", "runtime/postgresql/bin", "runtime/pg/bin", "postgres/bin", "pgsql/bin" },
            "initdb", "postgres");
        if (bin == null)
            throw new InvalidOperationException(
                "未找到 PostgreSQL 可执行文件（initdb/postgres）。请将便携版 PostgreSQL 放到安装目录 runtime/postgres/bin，" +
                "或用 --pg-bin / 环境变量 HOMEAV_PG_BIN 指定目录（Next 必须使用内置本机 PostgreSQL）。");
        _pgBinDir = bin;

        var port = _config.Postgres.Port;
        if (ProcessHelpers.IsPortOpen("127.0.0.1", port))
        {
            LauncherLog.Warn($"PostgreSQL 端口 {port} 已被占用，视为已有服务运行中，跳过启动");
            return;
        }

        _pgData = string.IsNullOrWhiteSpace(_config.Postgres.DataDir) ? Path.Combine(_dataDir, "data", "postgres") : _config.Postgres.DataDir;
        Directory.CreateDirectory(_pgData);
        CleanupStalePostgresLocks(_pgData, port);

        var user = string.IsNullOrWhiteSpace(_config.Postgres.User) ? "homeav" : _config.Postgres.User;
        var password = _config.Postgres.Password ?? "";
        if (!File.Exists(Path.Combine(_pgData, "PG_VERSION")))
        {
            var initdb = ProcessHelpers.FindInDir(bin, "initdb")!;
            LauncherLog.Info($"初始化 PostgreSQL 数据目录：{_pgData}");
            var args = new List<string> { "-D", _pgData, "-U", user, "--encoding=UTF8", "--no-locale" };
            string? pwFile = null;
            try
            {
                if (!string.IsNullOrEmpty(password))
                {
                    pwFile = Path.Combine(Path.GetTempPath(), $"homeav-pg-pw-{Guid.NewGuid():N}");
                    File.WriteAllText(pwFile, password);
                    args.Add("--auth=scram-sha-256");
                    args.Add($"--pwfile={pwFile}");
                }
                else
                {
                    args.Add("--auth=trust");
                }
                var (code, output) = await ProcessHelpers.RunCaptureAsync(initdb, args, null, 180_000);
                if (code != 0)
                    throw new InvalidOperationException($"initdb 失败（exit {code}）：{Tail(output)}");
            }
            finally
            {
                if (pwFile != null) { try { File.Delete(pwFile); } catch { } }
            }
        }

        var postgres = ProcessHelpers.FindInDir(bin, "postgres")!;
        var pargs = new[] { "-D", _pgData, "-p", port.ToString(), "-h", "127.0.0.1", "-k", _pgData };
        _postgres = ProcessHelpers.StartLogged("postgres", postgres, pargs, null, _pgData, Path.Combine(_logsDir, "postgres.log"));
        if (!await ProcessHelpers.WaitTcpAsync("127.0.0.1", port, TimeSpan.FromSeconds(30), _postgres))
        {
            var tail = ReadLogTail(Path.Combine(_logsDir, "postgres.log"));
            throw new InvalidOperationException($"PostgreSQL 启动失败或超时（端口 {port}）。{tail}");
        }
        await EnsureDatabaseAsync(bin);
        LauncherLog.Info($"PostgreSQL 已就绪：127.0.0.1:{port}/{_config.Postgres.Database}");
    }

    /// <summary>
    /// PostgreSQL 只依据 postmaster.pid 中的 PID 判断实例是否存活。系统休眠/异常退出后，
    /// 这个 PID 可能被无关进程复用，导致 PostgreSQL 永远拒绝启动；端口已确认未监听时，
    /// 若锁里的进程不存在或不是 postgres，就把 pid/socket 锁备份后清理。只改名，不删除。
    /// </summary>
    private static void CleanupStalePostgresLocks(string dataDir, int port)
    {
        var pidFile = Path.Combine(dataDir, "postmaster.pid");
        var socketFile = Path.Combine(dataDir, $".s.PGSQL.{port}");
        var socketLockFile = socketFile + ".lock";
        var lockFiles = new[] { pidFile, socketLockFile, socketFile };
        var existingLocks = lockFiles.Where(Path.Exists).ToArray();
        if (existingLocks.Length == 0) return;

        var lockPids = new[] { pidFile, socketLockFile }
            .Where(Path.Exists)
            .Select(ReadPidFile)
            .Where(pid => pid.HasValue)
            .Select(pid => pid!.Value)
            .Distinct()
            .ToArray();
        if (lockPids.Length > 0 && lockPids.Any(IsPostgresProcessAlive))
        {
            LauncherLog.Warn($"PostgreSQL 端口 {port} 未就绪，但锁文件对应的 PID {string.Join("/", lockPids)} 仍是 postgres 进程；保留锁文件");
            return;
        }

        var reason = lockPids.Length == 0
            ? "无法读取锁中的 PID"
            : $"PID {string.Join("/", lockPids)} 已不存在或已被其他进程复用";
        foreach (var path in existingLocks)
        {
            try
            {
                var backup = $"{path}.stale-{DateTime.Now:yyyyMMdd-HHmmss}";
                for (var suffix = 2; Path.Exists(backup); suffix++)
                    backup = $"{path}.stale-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix}";
                File.Move(path, backup);
                LauncherLog.Warn($"清理陈旧 PostgreSQL 锁（{reason}）：{Path.GetFileName(path)} → {Path.GetFileName(backup)}");
            }
            catch (Exception ex)
            {
                LauncherLog.Warn($"清理陈旧 PostgreSQL 锁失败：{path}：{ex.Message}");
            }
        }
    }

    private static int? ReadPidFile(string path)
    {
        try
        {
            var first = File.ReadLines(path).FirstOrDefault()?.Trim();
            return int.TryParse(first, out var pid) && pid > 0 ? pid : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPostgresProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            return name.Equals("postgres", StringComparison.OrdinalIgnoreCase)
                || name.Equals("postmaster", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            // 无法读取进程信息时保守处理，避免误删可能仍在运行的数据库锁
            return true;
        }
    }

    private async Task EnsureDatabaseAsync(string bin)
    {
        var port = _config.Postgres.Port.ToString();
        var user = string.IsNullOrWhiteSpace(_config.Postgres.User) ? "homeav" : _config.Postgres.User;
        var db = string.IsNullOrWhiteSpace(_config.Postgres.Database) ? "javlibrary" : _config.Postgres.Database;
        var env = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(_config.Postgres.Password)) env["PGPASSWORD"] = _config.Postgres.Password;

        var psql = ProcessHelpers.FindInDir(bin, "psql");
        if (psql != null)
        {
            var escaped = db.Replace("'", "''");
            var (code, output) = await ProcessHelpers.RunCaptureAsync(psql, new[]
            {
                "-h", "127.0.0.1", "-p", port, "-U", user, "-d", "postgres",
                "-tAc", $"SELECT 1 FROM pg_database WHERE datname = '{escaped}'"
            }, env, 30_000);
            if (code == 0 && output.Trim().StartsWith("1"))
            {
                LauncherLog.Info($"数据库 {db} 已存在");
                return;
            }
            var quoted = "\"" + db.Replace("\"", "\"\"") + "\"";
            var (code2, output2) = await ProcessHelpers.RunCaptureAsync(psql, new[]
            {
                "-h", "127.0.0.1", "-p", port, "-U", user, "-d", "postgres",
                "-c", $"CREATE DATABASE {quoted}"
            }, env, 30_000);
            if (code2 != 0 && !output2.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"创建数据库 {db} 失败：{Tail(output2)}");
            LauncherLog.Info($"已创建数据库 {db}");
            return;
        }

        var createdb = ProcessHelpers.FindInDir(bin, "createdb");
        if (createdb != null)
        {
            var (code, output) = await ProcessHelpers.RunCaptureAsync(createdb, new[]
            {
                "-h", "127.0.0.1", "-p", port, "-U", user, "-w", db
            }, env, 30_000);
            if (code != 0 && !output.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                LauncherLog.Warn($"createdb 返回非 0（{Tail(output)}），将由引擎启动时自动创建数据库");
            return;
        }
        LauncherLog.Warn("未找到 psql/createdb，跳过建库；将由引擎启动时自动创建数据库");
    }

    // ───────────────────────── Redis ─────────────────────────

    private async Task StartRedisAsync()
    {
        // Next 强制使用本应用自带的本机 Redis（不再支持 external 外部 Redis 模式）
        var bin = ProcessHelpers.ResolveBinDir(
            _config.Redis.BinDir,
            "HOMEAV_REDIS_BIN",
            new[] { "runtime/redis/bin", "runtime/valkey/bin", "redis/bin", "valkey/bin" },
            "redis-server", "valkey-server");
        if (bin == null)
            throw new InvalidOperationException(
                "未找到 Redis/Valkey 可执行文件（redis-server/valkey-server）。请将便携版放到安装目录 runtime/redis/bin，" +
                "或用 --redis-bin / 环境变量 HOMEAV_REDIS_BIN 指定目录（Next 必须使用内置本机 Redis）。");
        _redisBinDir = bin;

        var port = _config.Redis.Port;
        if (ProcessHelpers.IsPortOpen("127.0.0.1", port))
        {
            LauncherLog.Warn($"Redis 端口 {port} 已被占用，视为已有服务运行中，跳过启动");
            return;
        }

        var server = ProcessHelpers.FindInDir(bin, "redis-server") ?? ProcessHelpers.FindInDir(bin, "valkey-server")!;
        _redisData = string.IsNullOrWhiteSpace(_config.Redis.DataDir) ? Path.Combine(_dataDir, "data", "redis") : _config.Redis.DataDir;
        Directory.CreateDirectory(_redisData);
        var args = new[]
        {
            "--port", port.ToString(), "--bind", "127.0.0.1", "--dir", _redisData,
            "--appendonly", "yes", "--save", ""
        };
        _redis = ProcessHelpers.StartLogged("redis", server, args, null, _redisData, Path.Combine(_logsDir, "redis.log"));
        if (!await ProcessHelpers.WaitTcpAsync("127.0.0.1", port, TimeSpan.FromSeconds(15), _redis))
        {
            var tail = ReadLogTail(Path.Combine(_logsDir, "redis.log"));
            throw new InvalidOperationException($"Redis 启动失败或超时（端口 {port}）。{tail}");
        }
        LauncherLog.Info($"Redis 已就绪：127.0.0.1:{port}");
    }

    // ───────────────────────── Bark（随包 bark-server，可选）─────────────────────────

    private static string BarkSignature(BarkServiceConfig? c)
    {
        c ??= new BarkServiceConfig();
        return $"{c.Mode}|{c.Host}|{c.Port}|{c.BinDir}|{c.DataDir}|{c.Url}";
    }

    /// <summary>配置中心保存 Bark 端口/对外访问选项会写入 launcher.json；检测到变化自动重启随包 Bark。</summary>
    private async Task CheckBarkConfigChangeAsync()
    {
        try
        {
            var path = LauncherConfigStore.ConfigPath(_dataDir);
            if (!File.Exists(path)) return;
            var mtime = File.GetLastWriteTimeUtc(path);
            if (mtime == _launcherConfigMtime) return;
            _launcherConfigMtime = mtime;
            var latest = LauncherConfigStore.Load(_dataDir, out _);
            var nb = latest.Bark ?? new BarkServiceConfig();
            var sig = BarkSignature(nb);
            if (sig == _barkSig) { _config.Bark = nb; return; }
            LauncherLog.Info($"Bark 配置已变更，重启随包 Bark（host={nb.Host}, port={nb.Port}, mode={nb.Mode}）…");
            _config.Bark = nb;
            await StopBarkAsync();
            await StartBarkAsync();
        }
        catch (Exception ex)
        {
            LauncherLog.Warn($"重新加载 Bark 配置失败：{ex.Message}");
        }
    }

    private async Task StartBarkAsync()
    {
        var cfg = _config.Bark ?? new BarkServiceConfig();
        _barkSig = BarkSignature(cfg);
        var mode = (cfg.Mode ?? "managed").Trim().ToLowerInvariant();
        if (mode == "disabled")
        {
            LauncherLog.Info("Bark：已禁用（不启动本机服务）");
            return;
        }
        if (mode != "managed")
        {
            LauncherLog.Info($"Bark：使用 {mode} 模式（{cfg.Url}）");
            return;
        }
        var port = cfg.Port > 0 ? cfg.Port : 9096;
        if (ProcessHelpers.IsPortOpen("127.0.0.1", port))
        {
            LauncherLog.Warn($"Bark 端口 {port} 已被占用，视为已有服务运行中，跳过启动");
            return;
        }
        var binDir = ProcessHelpers.ResolveBinDir(
            cfg.BinDir,
            "HOMEAV_BARK_BIN",
            new[] { "runtime/bark-server", "runtime/bark", "bark-server" },
            "bark-server");
        if (binDir == null)
        {
            LauncherLog.Warn("未找到随包 bark-server 二进制（安装目录 runtime/bark-server），跳过本机 Bark 服务；" +
                             "可在「配置中心 → Bark」改填公共服务器 https://api.day.app 或外部地址。");
            return;
        }
        var exe = ProcessHelpers.FindInDir(binDir, "bark-server")!;
        var data = string.IsNullOrWhiteSpace(cfg.DataDir) ? Path.Combine(_dataDir, "data", "bark") : cfg.DataDir;
        Directory.CreateDirectory(data);
        var bindHost = string.IsNullOrWhiteSpace(cfg.Host) ? "0.0.0.0" : cfg.Host.Trim();
        var args = new[] { "-addr", $"{bindHost}:{port}", "-data", data };
        _bark = ProcessHelpers.StartLogged("bark", exe, args, null, data, Path.Combine(_logsDir, "bark.log"));
        if (!await ProcessHelpers.WaitTcpAsync("127.0.0.1", port, TimeSpan.FromSeconds(15), _bark))
        {
            var tail = ReadLogTail(Path.Combine(_logsDir, "bark.log"));
            LauncherLog.Warn($"Bark 启动失败或超时（端口 {port}）：{tail}");
            return;
        }
        LauncherLog.Info($"Bark 已就绪：http://{bindHost}:{port}（数据目录 {data}）");
    }

    private async Task StopBarkAsync()
    {
        if (_bark == null) return;
        try
        {
            if (!_bark.HasExited)
            {
                LauncherLog.Info("停止 Bark…");
                await ProcessHelpers.StopProcessAsync(_bark, 5_000);
            }
        }
        finally { _bark = null; }
    }

    // ───────────────────────── 引擎 ─────────────────────────

    private async Task StartEngineAsync()
    {
        var engine = ResolveEnginePath()
            ?? throw new InvalidOperationException(
                "未找到 HomeAvServerHeadless 引擎。请将引擎发布到安装目录 engine/ 下，" +
                "或用 --engine / 环境变量 HOMEAV_ENGINE 指定 HomeAvServerHeadless 可执行文件或 .dll。");

        string exe;
        var args = new List<string>();
        if (engine.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var dotnet = ResolveDotnet()
                ?? throw new InvalidOperationException("引擎是 .dll，但未找到 dotnet 运行时。请使用自包含发布，或设置 HOMEAV_DOTNET / 安装 .NET 运行时。");
            exe = dotnet;
            args.Add(engine);
        }
        else
        {
            exe = engine;
        }

        var env = new Dictionary<string, string>
        {
            ["HOMEAV_CONFIG_DIR"] = _configDir,
            ["HOMEAV_DATA_DIR"] = _dataDir,
            ["HOMEAV_PG_PORT"] = _config.Postgres.Port.ToString(),
            ["HOMEAV_REDIS_PORT"] = _config.Redis.Port.ToString(),
            ["HOMEAV_PG_USER"] = string.IsNullOrWhiteSpace(_config.Postgres.User) ? "homeav" : _config.Postgres.User,
            ["HOMEAV_PG_PASSWORD"] = _config.Postgres.Password ?? "",
            ["HOMEAV_PG_DATABASE"] = string.IsNullOrWhiteSpace(_config.Postgres.Database) ? "javlibrary" : _config.Postgres.Database,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["ASPNETCORE_ENVIRONMENT"] = "Production"
        };
        var workDir = Path.GetDirectoryName(engine)!;
        _engine = ProcessHelpers.StartLogged("engine", exe, args, env, workDir, Path.Combine(_logsDir, "engine.log"));
        LauncherLog.Info($"正在启动引擎：{engine}");

        var mgmt = $"http://127.0.0.1:{_config.PortalPort}/api/auth/status";
        if (!await ProcessHelpers.WaitHttpAsync(mgmt, TimeSpan.FromSeconds(90), _engine))
        {
            var tail = ReadLogTail(Path.Combine(_logsDir, "engine.log"));
            throw new InvalidOperationException($"引擎启动失败或超时（{mgmt}）。{tail}");
        }
        var portal = $"http://127.0.0.1:{_config.PortalPort}/";
        if (!await ProcessHelpers.WaitHttpAsync(portal, TimeSpan.FromSeconds(30), _engine))
            LauncherLog.Warn($"门户 {portal} 暂未响应，请稍后手动刷新；日志：{Path.Combine(_logsDir, "engine.log")}");
        LauncherLog.Info("引擎已就绪");
    }

    private string? ResolveEnginePath()
    {
        var candidates = new List<string>();
        void AddCandidate(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            p = p.Trim();
            if (p.StartsWith("~/"))
                p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), p[2..]);
            if (Directory.Exists(p))
            {
                var names = OperatingSystem.IsWindows()
                    ? new[] { "HomeAvServerHeadless.exe", "HomeAvServerHeadless.dll" }
                    : new[] { "HomeAvServerHeadless", "HomeAvServerHeadless.dll" };
                foreach (var n in names) candidates.Add(Path.Combine(p, n));
            }
            else
            {
                candidates.Add(p);
            }
        }

        AddCandidate(_config.EnginePath);
        AddCandidate(Environment.GetEnvironmentVariable("HOMEAV_ENGINE"));

        var launcherDir = AppContext.BaseDirectory;
        var engineNames = OperatingSystem.IsWindows()
            ? new[] { "HomeAvServerHeadless.exe", "HomeAvServerHeadless.dll" }
            : new[] { "HomeAvServerHeadless", "HomeAvServerHeadless.dll" };
        foreach (var baseDir in new[]
                 {
                     Path.Combine(launcherDir, "engine"),
                     launcherDir,
                     Path.Combine(launcherDir, "..", "engine"),
                     Path.GetFullPath(Path.Combine(launcherDir, "..", "..", "..", "publish", "osx-arm64")),
                     Path.GetFullPath(Path.Combine(launcherDir, "..", "..", "..", "publish", "win-x64")),
                     Path.GetFullPath(Path.Combine(launcherDir, "..", "..", "..", "HomeAvServerHeadless", "bin", "Release", "net10.0"))
                 })
        {
            foreach (var n in engineNames) candidates.Add(Path.Combine(baseDir, n));
        }

        foreach (var c in candidates.Distinct())
        {
            if (File.Exists(c)) return Path.GetFullPath(c);
        }
        return null;
    }

    private static string? ResolveDotnet()
    {
        var env = Environment.GetEnvironmentVariable("HOMEAV_DOTNET");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var homeDotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (File.Exists(homeDotnet)) return homeDotnet;
        return ProcessHelpers.FindOnPath("dotnet");
    }

    // ───────────────────────── 停止 ─────────────────────────

    private async Task StopAllAsync()
    {
        if (_engine != null)
        {
            LauncherLog.Info("停止引擎…");
            await ProcessHelpers.StopProcessAsync(_engine, 10_000);
            _engine = null;
        }
        await StopBarkAsync();
        await StopRedisAsync();
        await StopPostgresAsync();
        LauncherLog.Info("已停止全部服务");
    }

    private async Task StopRedisAsync()
    {
        if (_redis == null) return;
        try
        {
            if (!_redis.HasExited)
            {
                LauncherLog.Info("停止 Redis…");
                var cli = _redisBinDir != null
                    ? (ProcessHelpers.FindInDir(_redisBinDir, "redis-cli") ?? ProcessHelpers.FindInDir(_redisBinDir, "valkey-cli"))
                    : (ProcessHelpers.FindOnPath("redis-cli") ?? ProcessHelpers.FindOnPath("valkey-cli"));
                if (cli != null)
                {
                    await ProcessHelpers.RunCaptureAsync(cli, new[] { "-h", "127.0.0.1", "-p", _config.Redis.Port.ToString(), "shutdown" }, null, 5_000);
                }
                await ProcessHelpers.StopProcessAsync(_redis, 5_000);
            }
        }
        finally
        {
            _redis = null;
        }
    }

    private async Task StopPostgresAsync()
    {
        if (_postgres == null) return;
        try
        {
            if (!_postgres.HasExited)
            {
                LauncherLog.Info("停止 PostgreSQL…");
                var pgCtl = _pgBinDir != null ? ProcessHelpers.FindInDir(_pgBinDir, "pg_ctl") : null;
                if (pgCtl != null && !string.IsNullOrEmpty(_pgData))
                {
                    await ProcessHelpers.RunCaptureAsync(pgCtl, new[] { "-D", _pgData, "stop", "-m", "fast", "-w", "-t", "30" }, null, 35_000);
                }
                await ProcessHelpers.StopProcessAsync(_postgres, 8_000);
            }
        }
        finally
        {
            _postgres = null;
        }
    }

    private static string ReadLogTail(string path, int maxChars = 1200)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var len = (int)Math.Min(fs.Length, 8192);
            fs.Seek(-len, SeekOrigin.End);
            using var sr = new StreamReader(fs);
            var text = sr.ReadToEnd();
            if (text.Length > maxChars) text = text[^maxChars..];
            return "日志尾部：\n" + text.Trim();
        }
        catch
        {
            return "";
        }
    }

    private static string Tail(string text, int max = 800)
    {
        text = (text ?? "").Trim();
        return text.Length <= max ? text : text[^max..];
    }
}
