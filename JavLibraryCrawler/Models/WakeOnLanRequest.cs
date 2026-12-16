namespace JavLibraryCrawler.Models;

public class WakeOnLanRequest
{
    public string MacAddress { get; set; } = string.Empty;
    public string BroadcastAddress { get; set; } = string.Empty;
    public int Port { get; set; } = 9;
}