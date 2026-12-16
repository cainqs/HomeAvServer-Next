using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace JavLibraryCrawler.Services;

public class WakeOnLanService
{
    private readonly ILogger<WakeOnLanService> _logger;

    private static readonly Regex MacRegex = new(
        @"^([0-9A-Fa-f]{2}[:-]){5}([0-9A-Fa-f]{2})$",
        RegexOptions.Compiled);

    public WakeOnLanService(ILogger<WakeOnLanService> logger)
    {
        _logger = logger;
    }

    public class WolResult
    {
        public bool Success { get; set; }
        public string? Error { get; set; }
    }

    public async Task<WolResult> SendMagicPacketAsync(string macAddress, string broadcastAddress, int port = 9)
    {
        if (!MacRegex.IsMatch(macAddress))
        {
            return new WolResult { Success = false, Error = "Invalid MAC address format. Use XX:XX:XX:XX:XX:XX or XX-XX-XX-XX-XX-XX" };
        }

        try
        {
            var macBytes = ParseMac(macAddress);
            var packet = BuildMagicPacket(macBytes);

            using var udpClient = new UdpClient();
            udpClient.EnableBroadcast = true;
            await udpClient.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Parse(broadcastAddress), port));

            _logger.LogInformation("Magic packet sent to {MacAddress} via {Broadcast}:{Port}",
                macAddress, broadcastAddress, port);

            return new WolResult { Success = true };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send magic packet to {MacAddress}", macAddress);
            return new WolResult { Success = false, Error = ex.Message };
        }
    }

    private static byte[] ParseMac(string mac)
    {
        var hex = mac.Replace(":", "").Replace("-", "");
        var bytes = new byte[6];
        for (int i = 0; i < 6; i++)
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        return bytes;
    }

    private static byte[] BuildMagicPacket(byte[] mac)
    {
        var packet = new byte[102];
        for (int i = 0; i < 6; i++)
            packet[i] = 0xFF;
        for (int i = 0; i < 16; i++)
            Array.Copy(mac, 0, packet, 6 + i * 6, 6);
        return packet;
    }
}