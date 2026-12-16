using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.StaticFiles;

namespace HomeAvServer.AvPlayer;

/// <summary>媒体扩展名 → Content-Type（Jellyfin/Emby 客户端用；原 WebDAV 删除后保留）。</summary>
public static class MediaTypes
{
    private static readonly FileExtensionContentTypeProvider _fallback = new();

    private static readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4",
        [".mkv"] = "video/x-matroska",
        [".avi"] = "video/x-msvideo",
        [".mov"] = "video/quicktime",
        [".qt"] = "video/quicktime",
        [".wmv"] = "video/x-ms-wmv",
        [".asf"] = "video/x-ms-asf",
        [".webm"] = "video/webm",
        [".ts"] = "video/mp2t",
        [".m2ts"] = "video/mp2t",
        [".mts"] = "video/mp2t",
        [".mpg"] = "video/mpeg",
        [".mpeg"] = "video/mpeg",
        [".flv"] = "video/x-flv",
        [".3gp"] = "video/3gpp",
        [".rm"] = "application/vnd.rn-realmedia",
        [".rmvb"] = "application/vnd.rn-realmedia",
        [".srt"] = "application/x-subrip",
        [".ass"] = "text/x-ssa",
        [".ssa"] = "text/x-ssa",
        [".vtt"] = "text/vtt",
        [".sub"] = "text/plain",
        [".idx"] = "text/plain",
        [".smi"] = "application/x-sami",
        [".sup"] = "application/octet-stream",
        [".ttml"] = "application/ttml+xml",
        [".dfxp"] = "application/ttml+xml",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
    };

    public static string Get(string path)
    {
        var ext = Path.GetExtension(path);
        if (!string.IsNullOrEmpty(ext) && _map.TryGetValue(ext, out var t)) return t;
        if (_fallback.TryGetContentType(path, out var c)) return c;
        return "application/octet-stream";
    }
}

/// <summary>局域网地址判定（原 WebDavAuth.IsLan；Jellyfin 的 AllowNonLan 用）。</summary>
public static class IpUtil
{
    public static bool IsLan(IPAddress? ip)
    {
        if (ip == null) return true;
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal) return true;
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 ULA
            return false;
        }

        var bytes = ip.GetAddressBytes();
        if (bytes[0] == 10) return true;                                   // 10/8
        if (bytes[0] == 172 && (bytes[1] & 0xF0) == 16) return true;        // 172.16/12
        if (bytes[0] == 192 && bytes[1] == 168) return true;               // 192.168/16
        if (bytes[0] == 169 && bytes[1] == 254) return true;               // 169.254/16
        if (bytes[0] == 100 && (bytes[1] & 0xC0) == 0x40) return true;     // 100.64/10 Tailscale
        return false;
    }
}
