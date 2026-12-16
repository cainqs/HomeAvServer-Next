namespace Managers.Helper;

public static class Log
{
    public static void Info(string message) => System.Diagnostics.Debug.WriteLine($"[INFO] {message}");

    public static void Error(string message) => System.Diagnostics.Debug.WriteLine($"[ERROR] {message}");

    public static void Debug(string message) => System.Diagnostics.Debug.WriteLine($"[DEBUG] {message}");
}
