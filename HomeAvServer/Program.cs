using HomeAvServer.AvPlayer;
using HomeAvServer.Config;
using JavLibraryCrawler;
using Managers.Helper;
using Managers.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace HomeAvServer
{
    internal static class Program
    {
        private static AvPlayerService? _avPlayerService;
        private static ManagementService? _managementService;
        private static JellyfinService? _jellyfinService;
        private static ServiceProvider? _remoteServiceProvider;

        [STAThread]
        static void Main()
        {
            // 单实例锁：程序已在运行（可能最小化到系统托盘）时，阻止第二个进程打开
            using var mutex = new Mutex(true, "HomeAvServer_SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                MessageBox.Show(
                    "HomeAvServer 已在运行（可能已最小化到系统托盘）。",
                    "HomeAvServer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // 全局暗色：让系统色控件（原生下拉、勾选方块、禁用态底色等）跟随暗色，
            // 与 UiTheme 的显式着色互补（显式颜色优先级更高，不受影响）。
            Application.SetColorMode(SystemColorMode.Dark);

            AppConfig.Initialize(AppContext.BaseDirectory);
            DriveConfigStore.Load();
            ApplicationConfiguration.Initialize();

            // 全局异常兜底：WinForms UI 线程 / 后台线程的未处理异常弹窗提示并写入日志，
            // 而不是静默白屏或崩溃。任务未观察异常（async void 遗漏 catch）也观测掉避免进程被终结。
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => ShowFatalError("UI 线程异常", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                ShowFatalError("后台线程异常", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "未知异常"));
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                Log.Debug($"UnobservedTaskException: {e.Exception}");
                e.SetObserved();
            };

            // 启动时选择：本地 HTTP 服务（自托管 kernel）或 远程 API（后端由别处提供）
            if (!StartupModeDialog.ChooseMode())
            {
                return; // 用户取消 → 退出
            }

            // 首次启动（尚无 drives-config.json / 无任何盘符）时，弹窗让用户配置本地扫描文件夹。
            if (DriveConfigStore.Drives.Count == 0)
            {
                using var configForm = new DrivesConfigForm();
                configForm.ShowDialog();
            }

            if (ApiSetting.IsLocal)
            {
                // 本地 kernel：自托管 AvPlayer(3100) + Management(3200) + Jellyfin(3400，可选) + 爬虫后台任务
                StartAvPlayer();
                StartManagement();
                StartJellyfin();
            }
            else
            {
                // 远程 API：不启动 kernel（端口不占用、不重复扫描/爬虫），
                // 仅进程内初始化数据库/爬虫服务供 FileManager 使用；Web/API 由别处提供
                InitializeRemoteServices();
            }

            // 115 登录态获取已集中到 Mac 引擎（Mac 上带 --remote-debugging-port 的 115 浏览器按需经 CDP 直读）。
            // Windows 不再驱动任何 115 浏览器/CDP，也就不再启动 D115SessionRefreshService 周期保鲜。
            // Windows 侧「115下载」Tab 为门户同款能力的桌面版（经 Management HTTP API 操作引擎机），见 Main.D115Session.cs。

            // Graceful shutdown on app exit
            Application.ApplicationExit += async (s, e) =>
            {
                Log.Debug("Shutting down servers...");
                if (_avPlayerService != null)
                {
                    await _avPlayerService.StopAsync();
                    _avPlayerService.Dispose();
                }
                if (_managementService != null)
                {
                    await _managementService.StopAsync();
                    _managementService.Dispose();
                }
                if (_jellyfinService != null)
                {
                    try { await _jellyfinService.StopAsync(); } catch { }
                    _jellyfinService.Dispose();
                }
                _remoteServiceProvider?.Dispose();
                _remoteServiceProvider = null;
            };

            Application.Run(new Main());
        }

        private static void ShowFatalError(string title, Exception ex)
        {
            try
            {
                Log.Debug($"[{title}] {ex}");
                MessageBox.Show(
                    $"{title}:\n\n{ex.Message}\n\n{ex.StackTrace}",
                    "HomeAvServer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch
            {
                // 弹窗本身失败时至少留日志；绝不二次抛出
            }
        }

        private static void StartAvPlayer()
        {
            _avPlayerService = new AvPlayerService();
            try
            {
                _avPlayerService.StartAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Debug($"AvPlayer: Failed to start: {ex.Message}");
                MessageBox.Show(
                    $"AvPlayer (port 3100) failed to start:\n{ex.Message}",
                    "AvPlayer Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static void StartManagement()
        {
            _managementService = new ManagementService();
            try
            {
                _managementService.StartAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Debug($"Management: Failed to start: {ex.Message}");
                MessageBox.Show(
                    $"Management (port 3200) failed to start:\n{ex.Message}",
                    "Management Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static void StartJellyfin()
        {
            _jellyfinService = new JellyfinService();
            try
            {
                _jellyfinService.StartAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Debug($"Jellyfin: Failed to start: {ex.Message}");
                MessageBox.Show(
                    $"Jellyfin (port {Managers.Settings.JellyfinSetting.Port}) failed to start:\n{ex.Message}",
                    "Jellyfin Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// 远程 API 模式：不起 Web 服务、不起爬虫后台任务，只注册并初始化 JavLibrary 各单例，
        /// 使 FileManager 的数据库/番号搜索等能力可用（DB/Redis 不可达时降级，不阻塞启动）。
        /// </summary>
        private static void InitializeRemoteServices()
        {
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddJavLibrary();
                services.AddSingleton<JavLibraryCrawler.Services.IHostPowerGate, PowerHostGate>();

                _remoteServiceProvider = services.BuildServiceProvider();
                JavLibraryServices.Initialize(_remoteServiceProvider);

                Log.Debug($"Api: remote mode (kernel 由别处提供)。远程 API: {ApiSetting.RemoteUrl}");
            }
            catch (Exception ex)
            {
                Log.Debug($"Api: remote services init error: {ex.Message}");
            }
        }
    }
}