using Managers;
using Managers.Helper;
using Managers.Settings;
using System.Threading;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 挂载自愈看门狗（随 HomeAvServer/AvPlayer/*.cs 双端编入 WinForms 与 Headless）：
/// 周期检查 drives-config 每个挂载点是否可用，检测到「未挂载 → 已挂载」边沿时，
/// 清掉 playTab 两级 Redis 缓存并触发 AvPlayer 重扫，让因盘未挂载而构建的空快照自动自愈，
/// 无需人工去点「强制刷新」。只做状态检查 + 清缓存 + 重扫，不改任何配置。
/// </summary>
public static class DriveMountWatchService
{
    private const int CheckIntervalSeconds = 60;

    public static async Task Run(CancellationToken ct)
    {
        // 基线：首轮不触发（避免启动时空盘时触发一次无意义的清缓存 + 重扫）
        var prev = GetMountStates();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(CheckIntervalSeconds), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var now = GetMountStates();
                foreach (var kv in now)
                {
                    if (!kv.Value) continue; // 仍未挂载
                    if (prev.TryGetValue(kv.Key, out var wasMounted) && wasMounted) continue; // 一直在线
                    await OnDriveMountedAsync(kv.Key);
                }
                prev = now;
            }
            catch (Exception ex)
            {
                Log.Debug($"[DriveMountWatch] 检测循环异常: {ex.Message}");
            }
        }
    }

    /// <summary>盘符 → 是否已挂载（mountPath 目录存在即视为挂载在线）。</summary>
    private static Dictionary<string, bool> GetMountStates()
    {
        var states = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var drive in DriveConfigStore.Drives)
        {
            if (string.IsNullOrWhiteSpace(drive.Letter) || string.IsNullOrWhiteSpace(drive.MountPath)) continue;
            states[drive.Letter] = Directory.Exists(drive.MountPath);
        }
        return states;
    }

    private static async Task OnDriveMountedAsync(string letter)
    {
        var drive = DriveConfigStore.Drives.FirstOrDefault(d =>
            string.Equals(d.Letter, letter, StringComparison.OrdinalIgnoreCase));
        var mountPath = drive?.MountPath ?? letter;
        Log.Debug($"[DriveMountWatch] {letter} 盘重新挂载（{mountPath}），清 playTab 缓存 + 重扫");

        try
        {
            // 清 playTab 两级 Redis 缓存：下次加载卡片库不再命中旧快照，落空后自动重扫
            await new RedisClient().DelASync(FileManager.PlayTabFilesRedisKey);
            await new RedisClient().DelASync(FileManager.PlayTabFileItemsRedisKey);
        }
        catch (Exception ex)
        {
            Log.Debug($"[DriveMountWatch] 清缓存失败（未配置 Redis 时忽略）: {ex.Message}");
        }

        // 触发 AvPlayer 重扫，让播放列表也拿到最新文件（与 drives-config 变更后的一致）
        var scanner = AvPlayerService.CurrentScanner;
        if (scanner == null) return;
        try
        {
            await scanner.ScanAsync();
            var v = scanner.GetVideos();
            Log.Debug($"[DriveMountWatch] 重扫完成: {v.Count} videos, {scanner.GetFolders().Count} folders");
        }
        catch (Exception ex)
        {
            Log.Debug($"[DriveMountWatch] 重扫失败: {ex.Message}");
        }
    }
}