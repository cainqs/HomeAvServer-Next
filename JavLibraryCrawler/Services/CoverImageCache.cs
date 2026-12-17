using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace JavLibraryCrawler.Services;

/// <summary>
/// 远程封面图统一缓存/代理：JavBus 需要 Referer 防盗链，DMM 等远程图也可能较慢。
/// 服务端统一拉取，带内存缓存 + 磁盘缓存（默认 &lt;dataDir&gt;/cover-cache，7 天）+ 并发限制 + 重试。
/// </summary>
public static class CoverImageCache
{
    private static readonly SemaphoreSlim Gate = new(6);
    private static readonly ConcurrentDictionary<string, (byte[] Bytes, string ContentType)> Mem = new();
    private static readonly TimeSpan Ttl = TimeSpan.FromDays(7);
    private const int MemMaxEntries = 800;

    private static string CacheDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("HOMEAV_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(env)) return Path.Combine(env.Trim(), "cover-cache");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsMacOS())
                return Path.Combine(home, "Library", "Application Support", "HomeAvServer", "cover-cache");
            if (OperatingSystem.IsWindows())
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(local, "HomeAvServer", "cover-cache");
            }
            return Path.Combine(home, ".local", "share", "HomeAvServer", "cover-cache");
        }
    }

    private static string KeyFor(string url)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool TryReadDisk(string bin, string ctPath, out (byte[] Bytes, string ContentType) value)
    {
        value = default;
        try
        {
            if (!File.Exists(bin)) return false;
            var fi = new FileInfo(bin);
            if (DateTime.UtcNow - fi.LastWriteTimeUtc > Ttl) return false;
            if (fi.Length <= 0 || fi.Length > 20 * 1024 * 1024) return false;
            var bytes = File.ReadAllBytes(bin);
            if (bytes.Length == 0) return false;
            var contentType = "image/jpeg";
            if (File.Exists(ctPath))
            {
                var ct = File.ReadAllText(ctPath).Trim();
                if (!string.IsNullOrEmpty(ct)) contentType = ct;
            }
            value = (bytes, contentType);
            return true;
        }
        catch { return false; }
    }

    private static void TrimMemoryIfNeeded()
    {
        if (Mem.Count <= MemMaxEntries) return;
        // 简单淘汰：清空大部分（磁盘缓存仍然保留，后续请求会重新读盘）
        var keep = new List<KeyValuePair<string, (byte[] Bytes, string ContentType)>>();
        foreach (var kv in Mem) { if (keep.Count >= MemMaxEntries / 2) break; keep.Add(kv); }
        Mem.Clear();
        foreach (var kv in keep) Mem.TryAdd(kv.Key, kv.Value);
    }

    public static async Task<(byte[] Bytes, string ContentType)?> GetAsync(string url, string referer = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        if (Mem.TryGetValue(url, out var mem)) return mem;

        var key = KeyFor(url);
        var dir = CacheDir;
        var bin = Path.Combine(dir, key + ".bin");
        var ctPath = Path.Combine(dir, key + ".ct");
        if (TryReadDisk(bin, ctPath, out var disk))
        {
            Mem[url] = disk;
            return disk;
        }

        await Gate.WaitAsync(ct);
        try
        {
            if (Mem.TryGetValue(url, out mem)) return mem;
            if (TryReadDisk(bin, ctPath, out disk))
            {
                Mem[url] = disk;
                return disk;
            }

            using var client = new HttpClient(new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(10),
                AutomaticDecompression = DecompressionMethods.All
            })
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/svg+xml,image/*,*/*;q=0.8");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");

            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (!string.IsNullOrWhiteSpace(referer)) request.Headers.Referrer = new Uri(referer);
                    using var response = await client.SendAsync(request, ct);
                    if (response.IsSuccessStatusCode)
                    {
                        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                        if (bytes.Length > 0)
                        {
                            var contentType = response.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
                            var value = (bytes, contentType);
                            Mem[url] = value;
                            TrimMemoryIfNeeded();
                            try
                            {
                                Directory.CreateDirectory(dir);
                                await File.WriteAllBytesAsync(bin, bytes, ct);
                                await File.WriteAllTextAsync(ctPath, contentType, ct);
                            }
                            catch { /* 磁盘缓存失败不影响返回 */ }
                            return value;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch { /* retry */ }
                if (attempt < 2) await Task.Delay(500, ct);
            }
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }
}
