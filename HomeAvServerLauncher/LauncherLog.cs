using System.Text;

namespace HomeAvServerLauncher;

/// <summary>启动器日志：同时输出到控制台与 &lt;dataDir&gt;/logs/launcher.log。</summary>
public static class LauncherLog
{
    private static readonly object Gate = new();
    private static StreamWriter? _file;

    public static string LogDir = "";

    public static void Initialize(string logDir)
    {
        LogDir = logDir;
        Directory.CreateDirectory(logDir);
        var path = Path.Combine(logDir, "launcher.log");
        _file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    public static void Child(string name, string line) => Write(name, line, toConsole: false);

    private static void Write(string tag, string message, bool toConsole = true)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] [{tag}] {message}";
        lock (Gate)
        {
            if (toConsole)
            {
                if (tag == "ERROR") Console.Error.WriteLine(line);
                else Console.WriteLine(line);
            }
            try { _file?.WriteLine(line); } catch { }
        }
    }
}
