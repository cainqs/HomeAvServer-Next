using System.Diagnostics;
using System.Net.Http;

namespace JavLibraryCrawler.Services;

/// <summary>
/// Scrapling 常驻抓取服务（fetcher_server.py）的进程管家：按 <see cref="CrawlerSetting.ScraplingWorkers"/>
/// 启动 N 个独立 fetcher 进程（各自一个 headless 会话，端口从 ScraplingUrl 起、跳过 FlareSolverr 端口），
/// 逐个崩溃自动重启（带退避）。端口若已被健康进程占用（部署遗留孤儿），视为「外部托管」adopt，
/// 静默不重启，避免 Address already in use 崩溃循环；外部进程死亡后自动接管。
/// 首次部署自动装依赖（bootstrap.py 建 venv + 装 scrapling + 装 Chromium）；宿主停机时 kill 整棵进程树
/// （防 Chromium 孤儿）。仅 local 模式（WinForms）与 Headless 经 StartBackgroundServices 启动；remote 模式不启动。
/// 服务不可用时仅记录日志，不影响宿主启动，FlareSolverr 模式照常工作。
/// </summary>
public class ScraplingService : BackgroundService
{
    private readonly ILogger<ScraplingService> _logger;
    private Process?[] _processes = Array.Empty<Process?>();

    public ScraplingService(ILogger<ScraplingService> logger)
    {
        _logger = logger;
    }

    /// <summary>依赖是否已安装（.installed 标记存在）。</summary>
    public bool Installed { get; private set; }

    /// <summary>是否有任一 fetcher worker 在运行。</summary>
    public bool Running => _processes.Any(p => p is { HasExited: false });

    /// <summary>最近一次错误（安装/启动失败原因），供 Dashboard 展示。</summary>
    public string? LastError { get; private set; }

    private static string BaseDir => Path.Combine(AppContext.BaseDirectory, "ScraplingFetcher");
    private static string MarkerPath => Path.Combine(BaseDir, ".installed");

    private static string VenvPython =>
        OperatingSystem.IsWindows()
            ? Path.Combine(BaseDir, ".venv", "Scripts", "python.exe")
            : Path.Combine(BaseDir, ".venv", "bin", "python");

    /// <summary>worker 端口分配（与 ScraplingFetcherClient 同源 CrawlerSetting.ScraplingWorkerPorts）。</summary>
    private static int ComputePort(int workerIndex)
    {
        var ports = CrawlerSetting.ScraplingWorkerPorts;
        return workerIndex < ports.Length ? ports[workerIndex] : ports[^1];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (!Directory.Exists(BaseDir))
            {
                LastError = $"未找到 scrapling-fetcher 目录（发布输出未携带？）: {BaseDir}";
                _logger.LogError("{Error}", LastError);
                return;
            }

            if (!File.Exists(MarkerPath))
            {
                if (!await EnsureInstalledAsync(stoppingToken))
                {
                    return;
                }
            }
            Installed = true;

            await RunPoolAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 正常停机
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ScraplingService 运行异常");
        }
        finally
        {
            KillAllProcesses();
        }
    }

    /// <summary>
    /// 首次部署安装依赖：运行 bootstrap.py（建 .venv、装 scrapling、装 Chromium、写 .installed）。
    /// 找不到系统 Python 或安装失败时记录中文错误并返回 false（可继续用 FlareSolverr）。
    /// </summary>
    private async Task<bool> EnsureInstalledAsync(CancellationToken ct)
    {
        var found = FindSystemPython();
        if (found == null)
        {
            LastError = "未检测到 Python3，无法自动安装 Scrapling 依赖（需先安装 Python3）。可继续使用 FlareSolverr 抓取。";
            _logger.LogError("{Error}", LastError);
            return false;
        }

        _logger.LogInformation("首次部署：自动安装 Scrapling 依赖（下载 Chromium 可能需要几分钟）...");
        var psi = new ProcessStartInfo
        {
            FileName = found.Value.cmd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = BaseDir,
        };
        foreach (var arg in found.Value.preArgs)
        {
            psi.ArgumentList.Add(arg);
        }
        psi.ArgumentList.Add("bootstrap.py");

        using (var process = Process.Start(psi))
        {
            if (process == null)
            {
                LastError = "bootstrap.py 启动失败（进程为空）。";
                _logger.LogError("{Error}", LastError);
                return false;
            }

            process.OutputDataReceived += (_, e) => { if (e.Data != null) _logger.LogInformation("[scrapling-install] {Line}", e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) _logger.LogWarning("[scrapling-install] {Line}", e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await process.WaitForExitAsync(ct);

            if (process.ExitCode != 0)
            {
                LastError = $"Scrapling 依赖安装失败（exit {process.ExitCode}）。可稍后手动运行 bootstrap.py，或继续使用 FlareSolverr。";
                _logger.LogError("{Error}", LastError);
                return false;
            }
        }

        return true;
    }

    /// <summary>常驻运行全部 worker：每个 worker 独立保活，进程退出（非停机）则带退避自动重启。</summary>
    private async Task RunPoolAsync(CancellationToken stoppingToken)
    {
        var workers = CrawlerSetting.ScraplingWorkerPorts.Length;
        _processes = new Process?[workers];

        var tasks = new List<Task>(workers);
        for (int i = 0; i < workers; i++)
        {
            var index = i;
            tasks.Add(Task.Run(() => RunOneAsync(index, stoppingToken), stoppingToken));
        }
        await Task.WhenAll(tasks);
    }

    /// <summary>单个 worker 的保活循环。</summary>
    private async Task RunOneAsync(int workerIndex, CancellationToken stoppingToken)
    {
        var port = ComputePort(workerIndex);

        while (!stoppingToken.IsCancellationRequested)
        {
            if (_processes[workerIndex] is { HasExited: false })
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                continue;
            }

            var p = StartWorker(workerIndex, port);
            if (p == null)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                continue;
            }

            _processes[workerIndex] = p;
            _logger.LogInformation("Scrapling fetcher worker {Worker} 已启动 (pid={Pid}, port={Port})", workerIndex, p.Id, port);

            try
            {
                await p.WaitForExitAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (stoppingToken.IsCancellationRequested) break;

            if (p.ExitCode != 0)
            {
                // 启动即崩溃（最常见：端口被占用）。若端口已被健康进程服务，视为外部托管，静默等待不重启。
                if (await IsHealthyAsync(port))
                {
                    _logger.LogWarning("Scrapling fetcher worker {Worker} 端口 {Port} 已被健康进程占用，跳过重启（外部托管，外部进程死亡后自动接管）", workerIndex, port);
                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                    continue;
                }

                _logger.LogWarning("Scrapling fetcher worker {Worker} 退出码 {ExitCode}，10s 后重启...", workerIndex, p.ExitCode);
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
            else
            {
                _logger.LogInformation("Scrapling fetcher worker {Worker} 正常退出", workerIndex);
            }
        }
    }

    /// <summary>启动一个 fetcher 进程；返回 null 表示启动失败。</summary>
    private Process? StartWorker(int workerIndex, int port)
    {
        var psi = new ProcessStartInfo
        {
            FileName = VenvPython,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = BaseDir,
        };
        psi.ArgumentList.Add("fetcher_server.py");
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString());

        try
        {
            var process = Process.Start(psi);
            if (process == null)
            {
                LastError = $"worker {workerIndex} 启动失败（进程为空）。";
                _logger.LogError("{Error}", LastError);
                return null;
            }

            process.OutputDataReceived += (_, e) => { if (e.Data != null) _logger.LogInformation("[scrapling:{Worker}] {Line}", workerIndex, e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) _logger.LogWarning("[scrapling:{Worker}] {Line}", workerIndex, e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch (Exception ex)
        {
            LastError = $"无法启动 worker {workerIndex} (port {port}): {ex.Message}";
            _logger.LogError(ex, "{Error}", LastError);
            return null;
        }
    }

    /// <summary>探测端口上是否已有健康 fetcher 在服务（用于 adopt 外部托管进程）。</summary>
    private static async Task<bool> IsHealthyAsync(int port)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var response = await client.GetAsync($"http://127.0.0.1:{port}/health");
            return response.StatusCode == System.Net.HttpStatusCode.OK;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>宿主停机时 kill 所有自启 worker 的整棵进程树，防止 Chromium 子进程变成孤儿。</summary>
    private void KillAllProcesses()
    {
        foreach (var p in _processes)
        {
            if (p is { HasExited: false })
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(5000);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "结束 Scrapling fetcher 进程失败");
                }
            }
        }
    }

    /// <summary>
    /// 查找系统 Python：POSIX 依次 python3/python；Windows 依次 py -3/python。
    /// </summary>
    private static (string cmd, string[] preArgs)? FindSystemPython()
    {
        if (OperatingSystem.IsWindows())
        {
            if (CommandExists("py")) return ("py", new[] { "-3" });
            if (CommandExists("python")) return ("python", Array.Empty<string>());
            return null;
        }

        if (CommandExists("python3")) return ("python3", Array.Empty<string>());
        if (CommandExists("python")) return ("python", Array.Empty<string>());
        return null;
    }

    private static bool CommandExists(string command)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "where" : "which",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(command);

            using var p = Process.Start(psi);
            if (p == null)
            {
                return false;
            }
            p.WaitForExit(3000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
