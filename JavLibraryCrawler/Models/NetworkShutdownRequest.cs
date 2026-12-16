namespace JavLibraryCrawler.Models;

public class NetworkShutdownRequest
{
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string Username { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string Os { get; set; } = "linux"; // linux, windows, macos
    public bool Force { get; set; }
    public bool Reboot { get; set; }
    public int DelayMinutes { get; set; }
}