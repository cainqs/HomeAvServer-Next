using Managers;
using Newtonsoft.Json;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 115 离线下载批量队列（Redis）。
/// 一个入队消息 = 一个批次（包含多个磁力/HTTP 链接），不是一链接一消息。
/// 存储布局：
///   d115:offline:queue      Redis list：待扩展认领的批次 JSON（LPUSH 入队，RPOPLPUSH 认领）
///   d115:offline:processing Redis list：已被扩展认领、等待回报结果的批次 JSON
///   d115:offline:last-result Redis string：最近一次处理结果摘要（TTL 2h，供页面展示）
/// 消费完成（扩展回报结果）后从 processing 列表移除该批次并写入 last-result；pending/processing 队列为空时即清理干净。
/// </summary>
public static class D115OfflineBatchQueue
{
    public const string QueueKey = "d115:offline:queue";
    public const string ProcessingKey = "d115:offline:processing";
    public const string LastResultKey = "d115:offline:last-result";
    private const int LastResultTtlSeconds = 7200;

    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static readonly string[] AllowedPrefixes = { "magnet:", "http://", "https://" };

    public sealed class Batch
    {
        [JsonProperty("id")] public string Id { get; set; } = "";
        [JsonProperty("urls")] public List<string> Urls { get; set; } = new();
        [JsonProperty("createdAt")] public long CreatedAt { get; set; }
        [JsonProperty("claimedAt")] public long? ClaimedAt { get; set; }
    }

    public sealed class BatchResult
    {
        [JsonProperty("batchId")] public string BatchId { get; set; } = "";
        [JsonProperty("ok")] public bool Ok { get; set; }
        [JsonProperty("msg")] public string Msg { get; set; } = "";
        [JsonProperty("added")] public int Added { get; set; }
        [JsonProperty("urlCount")] public int UrlCount { get; set; }
        [JsonProperty("completedAt")] public long CompletedAt { get; set; }
    }

    public sealed class QueueStatus
    {
        [JsonProperty("pending")] public long Pending { get; set; }
        [JsonProperty("processing")] public long Processing { get; set; }
        [JsonProperty("lastResult")] public BatchResult LastResult { get; set; }
    }

    public static List<string> NormalizeUrls(IEnumerable<string> urls)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in urls ?? Array.Empty<string>())
        {
            var u = (raw ?? "").Trim();
            if (u.Length == 0) continue;
            var lower = u.ToLowerInvariant();
            if (!AllowedPrefixes.Any(p => lower.StartsWith(p))) continue;
            if (!seen.Add(u)) continue;
            result.Add(u);
        }
        return result;
    }

    public static async Task<Batch> EnqueueAsync(IEnumerable<string> urls)
    {
        var list = NormalizeUrls(urls);
        if (list.Count == 0) throw new ArgumentException("没有有效的磁力链接或 HTTP(S) 链接");
        var batch = new Batch
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Urls = list,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        var json = JsonConvert.SerializeObject(batch);
        await new RedisClient().LPushAsync(QueueKey, json);
        return batch;
    }

    public static async Task<Batch> ClaimAsync()
    {
        var redis = new RedisClient();
        var raw = await redis.RPopLPushAsync(QueueKey, ProcessingKey);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var batch = JsonConvert.DeserializeObject<Batch>(raw);
            if (batch == null) return null;
            batch.ClaimedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return batch;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<bool> CompleteAsync(string batchId, bool ok, string msg, int added)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return false;
        await Gate.WaitAsync();
        try
        {
            var redis = new RedisClient();
            var processing = await redis.LRangeAsync(ProcessingKey, 0, -1) ?? Array.Empty<string>();
            string removedRaw = null;
            int urlCount = 0;
            Batch found = null;
            foreach (var raw in processing)
            {
                try
                {
                    var b = JsonConvert.DeserializeObject<Batch>(raw);
                    if (b != null && string.Equals(b.Id, batchId, StringComparison.OrdinalIgnoreCase))
                    {
                        removedRaw = raw;
                        found = b;
                        urlCount = b.Urls?.Count ?? 0;
                        break;
                    }
                }
                catch { /* skip malformed */ }
            }
            if (removedRaw != null)
                await redis.LRemAsync(ProcessingKey, 1, removedRaw);

            var result = new BatchResult
            {
                BatchId = batchId,
                Ok = ok,
                Msg = msg ?? "",
                Added = added,
                UrlCount = urlCount,
                CompletedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            await redis.SetASync(LastResultKey, JsonConvert.SerializeObject(result), LastResultTtlSeconds);
            return removedRaw != null;
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task<QueueStatus> GetStatusAsync()
    {
        var redis = new RedisClient();
        var pending = await redis.LLenAsync(QueueKey);
        var processing = await redis.LLenAsync(ProcessingKey);
        BatchResult last = null;
        try
        {
            var raw = await redis.GetASync<string>(LastResultKey);
            if (!string.IsNullOrWhiteSpace(raw)) last = JsonConvert.DeserializeObject<BatchResult>(raw);
        }
        catch { /* ignore */ }
        return new QueueStatus { Pending = pending, Processing = processing, LastResult = last };
    }

    public static async Task ClearAsync()
    {
        await Gate.WaitAsync();
        try
        {
            var redis = new RedisClient();
            await redis.DelASync(QueueKey);
            await redis.DelASync(ProcessingKey);
            await redis.DelASync(LastResultKey);
        }
        finally
        {
            Gate.Release();
        }
    }
}
