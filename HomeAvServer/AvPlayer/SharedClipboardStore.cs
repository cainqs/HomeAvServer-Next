using Managers;
using Newtonsoft.Json;
using System.Collections.Concurrent;
using System.Threading.Channels;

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
    // 单进程引擎内的实时推送订阅（SSE）：SetAsync 成功后把新快照推给所有打开页面
    private static readonly ConcurrentDictionary<Guid, Channel<Snapshot>> Subscribers = new();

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
            // 推送给所有实时订阅者（SSE）
            foreach (var kv in Subscribers) kv.Value.Writer.TryWrite(snap);
            return snap;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>订阅实时变更；返回的 IDisposable 释放时取消订阅。缓冲满时丢弃最旧值。</summary>
    public static IDisposable Subscribe(out ChannelReader<Snapshot> reader)
    {
        var id = Guid.NewGuid();
        var ch = Channel.CreateBounded<Snapshot>(new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        Subscribers[id] = ch;
        reader = ch.Reader;
        return new Subscription(id, ch);
    }

    private sealed class Subscription : IDisposable
    {
        private readonly Guid _id;
        private readonly Channel<Snapshot> _ch;
        public Subscription(Guid id, Channel<Snapshot> ch) { _id = id; _ch = ch; }
        public void Dispose()
        {
            Subscribers.TryRemove(_id, out _);
            _ch.Writer.TryComplete();
        }
    }
}
