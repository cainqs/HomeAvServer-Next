namespace Managers.Settings;

public class AvPlayerSetting
{
    public static int Port = 3100;
    public static string Host = "0.0.0.0";
    public static string AuthToken = "";
    public static int ScanIntervalSeconds = 300;
    public static List<AvPlayerDirectory> VideoDirectories = new();
}

public class AvPlayerDirectory
{
    public string Path { get; set; } = "";
    public string Label { get; set; } = "";
}