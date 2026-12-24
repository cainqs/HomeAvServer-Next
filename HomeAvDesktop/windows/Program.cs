using System.Threading;

namespace HomeAvDesktop;

internal static class Program
{
    // 单实例：壳常驻托盘且被写入开机自启（HKCU\...\Run），用户再次双击/手动启动时
    // 不再叠加第二个 HomeAvDesktop.exe，而是通知已运行实例把主窗口显示出来。
    private const string InstanceMutexName = @"Local\HomeAvDesktop.SingleInstance";
    private const string ShowWindowEventName = @"Local\HomeAvDesktop.ShowMainWindow";

    [STAThread]
    private static void Main()
    {
        using var showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        using var instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            try { showWindowEvent.Set(); } catch { }
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm(showWindowEvent));
    }
}
