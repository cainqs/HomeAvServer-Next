using Managers;
using Newtonsoft.Json;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 跨主机共享输入框（115 下载页粘贴/复制磁力链接用），状态存放在共享 Redis：
///   key = shared:clipboard，值为 JSON { text, version, updatedAt, updatedBy }
/// 任一端（server 网页 / client 桌面客户端）编辑都会整体覆盖该值并递增 version；
/// 各页面轮询 GET 获取最新内容，因此一端粘贴/清空，另一端随之更新。
/// </summary>
public static class SharedClipboardStore
{
    public const string Key = "shared:clipboard";

    private static readonly SemaphoreSlim Gate = new(1, 1);

    public sealed class Snapshot
    {
        [JsonProperty("text")] public string Text { get; set; } = "";
        [JsonProperty("version")] public long Version { get; set; }
        [JsonProperty("updatedAt")] public long UpdatedAt { get; set; }
        [JsonProperty("updatedBy")] public string UpdatedBy { get; set; } = "";
    }

    public static async Task<Snapshot> GetAsync()
    {
        try
        {
            var raw = await new RedisClient().GetASync<string>(Key);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var snap = JsonConvert.DeserializeObject<Snapshot>(raw);
                if (snap != null) return snap;
            }
        }
        catch
        {
            // Redis 不可用时返回空快照（页面显示为空）
        }
        return new Snapshot();
    }

    public static async Task<Snapshot> SetAsync(string text, string updatedBy)
    {
        await Gate.WaitAsync();
        try
        {
            var current = await GetAsync();
            var snap = new Snapshot
            {
                Text = text ?? "",
                Version = current.Version + 1,
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                UpdatedBy = updatedBy ?? ""
            };
            await new RedisClient().SetASync(Key, JsonConvert.SerializeObject(snap));
            return snap;
        }
        finally
        {
            Gate.Release();
        }
    }
}
