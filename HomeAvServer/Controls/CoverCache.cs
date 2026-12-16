using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Managers.Settings;

namespace HomeAvServer.Controls
{
    /// <summary>
    /// 封面下载 + 缩略图缓存。
    /// 下载后降采样到目标宽度，并在内存（降采样后的 JPEG 字节）与磁盘两级缓存，
    /// 避免翻页、切 Tab、缩放窗口时重复下载原图。
    /// </summary>
    public static class CoverCache
    {
        private const int DefaultMaxWidth = 480;

        private static readonly HttpClient _httpClient = new(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        // 内存缓存：URL -> 降采样后的 JPEG 字节。只缓存字节，每次按需解码出新 Bitmap，避免跨控件共享 Image 被重复 Dispose。
        private static readonly ConcurrentDictionary<string, byte[]> _memoryCache = new(StringComparer.Ordinal);

        public static async Task<Image> GetAsync(string url, int maxWidth = DefaultMaxWidth)
        {
            if (string.IsNullOrEmpty(url))
            {
                return null;
            }

            try
            {
                // 1. 内存缓存
                if (_memoryCache.TryGetValue(url, out var cachedBytes))
                {
                    return Decode(cachedBytes);
                }

                // 2. 磁盘缓存
                var diskPath = GetDiskPath(url);
                var diskBytes = await ReadDiskAsync(diskPath);
                if (diskBytes != null)
                {
                    _memoryCache[url] = diskBytes;
                    return Decode(diskBytes);
                }

                // 3. 下载原图并降采样
                var fullBytes = await DownloadAsync(url);
                if (fullBytes == null)
                {
                    return null;
                }

                var thumb = await Task.Run(() => DownscaleToJpeg(fullBytes, maxWidth));
                if (thumb == null)
                {
                    return null;
                }

                _memoryCache[url] = thumb;
                await WriteDiskAsync(diskPath, thumb);

                return Decode(thumb);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CoverCache.GetAsync] {ex.Message}");
                return null;
            }
        }

        private static async Task<byte[]> DownloadAsync(string url)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            try
            {
                var uri = new Uri(url);
                request.Headers.Referrer = new Uri($"{uri.Scheme}://{uri.Host}/");
            }
            catch
            {
                // 无法解析 URL 时忽略 Referer
            }

            var response = await _httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await response.Content.ReadAsByteArrayAsync();
        }

        private static byte[] DownscaleToJpeg(byte[] source, int maxWidth)
        {
            using var ms = new MemoryStream(source);
            using var img = Image.FromStream(ms);

            var targetWidth = Math.Min(maxWidth, img.Width);
            if (targetWidth <= 0)
            {
                targetWidth = img.Width;
            }
            var targetHeight = (int)Math.Round((double)img.Height * targetWidth / img.Width);

            using var bmp = new Bitmap(targetWidth, targetHeight);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(img, 0, 0, targetWidth, targetHeight);
            }

            using var outMs = new MemoryStream();
            bmp.Save(outMs, ImageFormat.Jpeg);
            return outMs.ToArray();
        }

        private static Image Decode(byte[] jpegBytes)
        {
            using var ms = new MemoryStream(jpegBytes);
            using var src = Image.FromStream(ms);
            // 克隆后释放中间 Image，避免每次解码泄漏一个 GDI 句柄；
            // GDI 句柄耗尽会让界面重绘（如托盘恢复时）明显变慢。
            return new Bitmap(src);
        }

        private static string GetDiskPath(string url)
        {
            using var sha1 = SHA1.Create();
            var hash = Convert.ToHexString(sha1.ComputeHash(Encoding.UTF8.GetBytes(url)));
            return Path.Combine(FolderSetting.ThumbnailLocation, "covers", hash + ".jpg");
        }

        private static async Task<byte[]> ReadDiskAsync(string path)
        {
            try
            {
                return await Task.Run(() => File.Exists(path) ? File.ReadAllBytes(path) : null);
            }
            catch
            {
                return null;
            }
        }

        private static async Task WriteDiskAsync(string path, byte[] bytes)
        {
            try
            {
                await Task.Run(() =>
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    if (!File.Exists(path))
                    {
                        File.WriteAllBytes(path, bytes);
                    }
                });
            }
            catch
            {
                // 磁盘不可写时退回纯内存缓存
            }
        }
    }
}
