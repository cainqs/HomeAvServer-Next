using System.Text.Json;
using StackExchange.Redis;

namespace JavLibraryCrawler.Services;

/// <summary>AV 文件来源标识（写入 Redis 条目的 source 字段）。</summary>
public static class AvFileSources
{
    public const string Everything = "everything";
    public const string D115 = "115";
    public static readonly string[] All = { Everything, D115 };
}

/// <summary>Redis 中的一条 AV 文件记录（来源 + 番号 + 完整文件名 + 文件大小）。</summary>
public class AvFileEntry
{
    /// <summary>完整番号（规范化：小写带连字符，如 vdd-100）；无法识别时为空串。</summary>
    public string Code { get; set; } = "";
    public string FileName { get; set; } = "";
    public long FileSize { get; set; }
    /// <summary>来源：everything（本地盘）/ 115（网盘）。</summary>
    public string Source { get; set; } = "";
    /// <summary>本地完整路径，或 115 中所在目录路径。</summary>
    public string Path { get; set; } = "";
    /// <summary>来源内唯一标识：本地=完整文件路径，115=文件 fid。</summary>
    public string Id { get; set; } = "";
    public string? DriveLetter { get; set; }
    public string? FolderName { get; set; }
    /// <summary>该条目最近一次写入 Redis 的时间（Unix 秒）。内容未变化时不重写。</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>每个来源最近一次扫描的元数据（成功/失败、数量、耗时等）。</summary>
public class AvFileSyncMeta
{
    public string Source { get; set; } = "";
    public long? LastAttemptAt { get; set; }
    public long? LastSuccessAt { get; set; }
    public bool Ok { get; set; }
    public int Count { get; set; }
    public int WithCode { get; set; }
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Removed { get; set; }
    /// <summary>缩量保护本次暂缓删除、旧缓存中存在但扫描未命中的条目数。</summary>
    public int Preserved { get; set; }
    public int Unchanged { get; set; }
    /// <summary>路径已枚举成功但读取文件大小失败的条目数（典型为超长 SMB 路径）。</summary>
    public int UnreadableMetadataCount { get; set; }
    public List<string> UnreadableMetadataSamples { get; set; } = new();
    public long DurationMs { get; set; }
    public string? Error { get; set; }
}

public class ScanApplyResult
{
    public int Scanned { get; set; }
    /// <summary>本次实际保留在来源 Hash 中的总条目数（含缩量保护保留的旧条目）。</summary>
    public int Total { get; set; }
    public int WithCode { get; set; }
    /// <summary>因本次扫描数量少于旧缓存总数而暂缓删除的旧条目数。</summary>
    public int Preserved { get; set; }
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Removed { get; set; }
    public int Unchanged { get; set; }
    public bool Changed { get; set; }
}

public class AvFileIndexStatus
{
    public bool RedisConnected { get; set; }
    public string? Error { get; set; }
    public long ByCodeCount { get; set; }
    public Dictionary<string, AvFileSourceStatus> Sources { get; set; } = new();
}

public class AvFileSourceStatus
{
    public long Count { get; set; }
    public AvFileSyncMeta? Meta { get; set; }
}

/// <summary>
/// AV 文件索引（Everything 本地 + 115 网盘）统一存 Redis，无过期时间：
///   - avfiles:entries:everything  Hash  field=完整文件路径  value=AvFileEntry JSON
///   - avfiles:entries:115         Hash  field=115 fid       value=AvFileEntry JSON
///   - avfiles:byCode              Hash  field=规范化番号    value=AvFileEntry[] JSON（查询用，按来源可含多条）
///   - avfiles:meta                Hash  field=来源          value=AvFileSyncMeta JSON
///
/// 写入规则（<see cref="ApplyScanResultAsync"/>）：
///   - 只有扫描完整成功后才调用，失败则完全不碰 Redis（保留旧数据）；
///   - 本次结果数量少于旧缓存总数时只新增/更新命中项，不删除本次未出现的旧项（防静默截断）；
///   - 与已有条目完全相同 → 跳过（重复不执行操作）；
///   - 新增/内容变化 → HSET，扫描结果里消失的 → HDEL（删除的从 Redis 去掉）；
///   - 来源 Hash 变化后整体重建 byCode（写临时 key 后 RENAME，重建失败旧索引不受影响）。
/// </summary>
public class AvFileIndexService
{
    public const string KeyPrefix = "avfiles";
    public const string MetaKey = KeyPrefix + ":meta";
    public const string ByCodeKey = KeyPrefix + ":byCode";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger<AvFileIndexService> _logger;
    private readonly object _connLock = new();
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private ConnectionMultiplexer? _conn;
    private string _connHost = "";

    public AvFileIndexService(ILogger<AvFileIndexService> logger)
    {
        _logger = logger;
    }

    public static string EntriesKey(string source) => $"{KeyPrefix}:entries:{source.ToLowerInvariant()}";

    private IDatabase? GetDb()
    {
        var host = CrawlerSetting.RedisConnection;
        if (string.IsNullOrWhiteSpace(host)) return null;

        lock (_connLock)
        {
            if (_conn != null && !string.Equals(_connHost, host, StringComparison.Ordinal))
            {
                try { _conn.Dispose(); } catch { }
                _conn = null;
            }
            if (_conn == null)
            {
                try
                {
                    var opts = ConfigurationOptions.Parse(host);
                    opts.AbortOnConnectFail = false;
                    opts.ConnectTimeout = 3000;
                    opts.SyncTimeout = 8000;
                    _conn = ConnectionMultiplexer.Connect(opts);
                    _connHost = host;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Redis 连接失败（{Host}），avfiles 索引不可用", host);
                    return null;
                }
            }
            return _conn.GetDatabase();
        }
    }

    /// <summary>配置页修改 Redis 后调用：断开旧连接，下次访问按新配置重连。</summary>
    public void Reconfigure()
    {
        lock (_connLock)
        {
            try { _conn?.Dispose(); } catch { }
            _conn = null;
            _connHost = "";
        }
    }

    /// <summary>
    /// 按番号批量查询（番号先规范化），返回 规范化番号 → 匹配条目列表。
    /// source 为空表示不限制来源（everything + 115 都返回）。
    /// </summary>
    public async Task<Dictionary<string, List<AvFileEntry>>> LookupAsync(
        IEnumerable<string>? rawCodes, string? source = null, CancellationToken ct = default)
    {
        var result = new Dictionary<string, List<AvFileEntry>>(StringComparer.OrdinalIgnoreCase);
        var db = GetDb();
        if (db == null) return result;

        var codes = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawCodes ?? Enumerable.Empty<string>())
        {
            var n = FavoriteCode.Normalize(raw);
            if (n.Length > 0 && seen.Add(n)) codes.Add(n);
        }
        if (codes.Count == 0) return result;

        try
        {
            const int batchSize = 200;
            for (int i = 0; i < codes.Count; i += batchSize)
            {
                var batch = codes.Skip(i).Take(batchSize).ToArray();
                var values = await db.HashGetAsync(ByCodeKey, batch.Select(c => (RedisValue)c).ToArray());
                for (int j = 0; j < batch.Length; j++)
                {
                    if (!values[j].HasValue) continue;
                    List<AvFileEntry>? list;
                    try { list = JsonSerializer.Deserialize<List<AvFileEntry>>(values[j].ToString(), JsonOpts); }
                    catch { list = null; }
                    if (list == null) continue;
                    if (!string.IsNullOrEmpty(source))
                        list = list.Where(e => string.Equals(e.Source, source, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (list.Count > 0) result[batch[j]] = list;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取 Redis avfiles 索引失败");
        }

        return result;
    }

    /// <summary>
    /// 过滤出存在于指定来源索引中的番号；返回调用方传入的原始番号写法（保持大小写）。
    /// </summary>
    public async Task<List<string>> FilterExistingAsync(
        IEnumerable<string>? rawCodes, string source, CancellationToken ct = default)
    {
        var list = rawCodes?
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? new List<string>();
        if (list.Count == 0) return new List<string>();

        var map = await LookupAsync(list, source, ct);
        var existing = new List<string>();
        foreach (var code in list)
        {
            var norm = FavoriteCode.Normalize(code);
            if (norm.Length > 0 && map.ContainsKey(norm)) existing.Add(code);
        }
        return existing;
    }

    /// <summary>
    /// 应用一次来源的全量扫描结果：增量计算变更、删除消失的条目、重建 byCode 索引。
    /// 扫描结果必须完整可靠（调用方保证扫描无失败才调用）。
    /// 写入方式：先在新临时 key 里写好完整的新 entries 与 byCode，再用 Lua 原子 RENAME 替换；
    /// 任一步失败只清理临时 key，线上旧数据保持不动（更新失败保留 Redis 数据）。
    /// </summary>
    public async Task<ScanApplyResult> ApplyScanResultAsync(
        string source, IReadOnlyDictionary<string, AvFileEntry> scanned, CancellationToken ct = default, bool allowShrink = false)
    {
        // local 与 115 会并发扫描；提交阶段串行化，避免两边各自基于旧数据重建全局 byCode 后互相覆盖。
        await _applyLock.WaitAsync(ct);
        try
        {
            return await ApplyScanResultCoreAsync(source, scanned, ct, allowShrink);
        }
        finally
        {
            _applyLock.Release();
        }
    }

    private async Task<ScanApplyResult> ApplyScanResultCoreAsync(
        string source, IReadOnlyDictionary<string, AvFileEntry> scanned, CancellationToken ct, bool allowShrink)
    {
        var db = GetDb() ?? throw new InvalidOperationException("Redis 未配置或不可达");
        source = source.ToLowerInvariant();
        var key = EntriesKey(source);

        var existingRaw = await db.HashGetAllAsync(key);
        var existingEntries = new Dictionary<string, AvFileEntry>(StringComparer.OrdinalIgnoreCase);
        var existingRawById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in existingRaw)
        {
            var id = kv.Name.ToString();
            var raw = kv.Value.ToString();
            existingRawById[id] = raw;
            try
            {
                var e = JsonSerializer.Deserialize<AvFileEntry>(raw, JsonOpts);
                if (e != null) existingEntries[id] = e;
            }
            catch { /* 损坏的旧值按不存在处理，会被新扫描结果覆盖 */ }
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var changedSerialized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changedEntries = new Dictionary<string, AvFileEntry>(StringComparer.OrdinalIgnoreCase);
        int added = 0, updated = 0, unchanged = 0;
        foreach (var kv in scanned)
        {
            if (string.IsNullOrEmpty(kv.Key)) continue;
            var e = kv.Value;
            if (existingEntries.TryGetValue(kv.Key, out var old) && SameContent(old, e))
            {
                unchanged++;
                continue;
            }
            if (existingEntries.ContainsKey(kv.Key)) updated++; else added++;
            var entry = new AvFileEntry
            {
                Code = e.Code,
                FileName = e.FileName,
                FileSize = e.FileSize,
                Source = source,
                Path = e.Path,
                Id = kv.Key,
                DriveLetter = e.DriveLetter,
                FolderName = e.FolderName,
                UpdatedAt = now
            };
            changedEntries[kv.Key] = entry;
            changedSerialized[kv.Key] = JsonSerializer.Serialize(entry, JsonOpts);
        }
        var missingIds = existingRawById.Keys.Where(id => !scanned.ContainsKey(id)).ToList();
        // 数量保护：新结果少于旧缓存总数时，无法区分「确实删除了文件」与「接口/文件系统静默返回了
        // 不完整子集」，因此只新增/更新本次确实拿到的条目，不删除本次未出现的旧条目。
        var preserveMissing = !allowShrink && scanned.Count < existingRawById.Count;
        var toDelete = preserveMissing ? new List<string>() : missingIds;

        var result = new ScanApplyResult
        {
            Scanned = scanned.Count,
            Added = added,
            Updated = updated,
            Removed = toDelete.Count,
            Unchanged = unchanged,
            Preserved = preserveMissing ? missingIds.Count : 0,
            Total = preserveMissing ? existingRawById.Count : scanned.Count,
            WithCode = preserveMissing
                ? existingEntries.Values.Count(e => !string.IsNullOrEmpty(e.Code))
                : scanned.Values.Count(e => !string.IsNullOrEmpty(e.Code))
        };

        // 完全无变化：不执行任何写操作（重复扫描 no-op）
        if (changedSerialized.Count == 0 && toDelete.Count == 0 && await db.KeyExistsAsync(ByCodeKey))
        {
            result.Changed = false;
            return result;
        }

        // 组装该来源最终 entries（未变条目保留旧原始值，不重写 UpdatedAt）
        var finalRaw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var finalEntries = new Dictionary<string, AvFileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in existingRawById)
        {
            if (!scanned.ContainsKey(kv.Key) && !preserveMissing) continue; // 完整结果确认已删除
            if (changedSerialized.ContainsKey(kv.Key)) continue;
            finalRaw[kv.Key] = kv.Value;
            if (existingEntries.TryGetValue(kv.Key, out var oldE)) finalEntries[kv.Key] = oldE;
        }
        foreach (var kv in changedSerialized)
        {
            finalRaw[kv.Key] = kv.Value;
            finalEntries[kv.Key] = changedEntries[kv.Key];
        }
        result.Total = finalRaw.Count;
        result.WithCode = finalEntries.Values.Count(e => !string.IsNullOrEmpty(e.Code));

        // 组装 byCode：本来源用 finalEntries；其它来源读现网 entries
        var byCode = new Dictionary<string, List<AvFileEntry>>(StringComparer.Ordinal);
        void AddToByCode(AvFileEntry e)
        {
            if (string.IsNullOrEmpty(e.Code)) return;
            if (!byCode.TryGetValue(e.Code, out var list))
            {
                list = new List<AvFileEntry>();
                byCode[e.Code] = list;
            }
            list.Add(e);
        }
        foreach (var e in finalEntries.Values) AddToByCode(e);
        foreach (var other in AvFileSources.All)
        {
            if (string.Equals(other, source, StringComparison.OrdinalIgnoreCase)) continue;
            var otherAll = await db.HashGetAllAsync(EntriesKey(other));
            foreach (var kv in otherAll)
            {
                try
                {
                    var e = JsonSerializer.Deserialize<AvFileEntry>(kv.Value.ToString(), JsonOpts);
                    if (e != null) AddToByCode(e);
                }
                catch { /* 跳过损坏值 */ }
            }
        }

        var tmpId = Guid.NewGuid().ToString("N");
        var entriesTmp = $"{key}:tmp:{tmpId}";
        var byCodeTmp = $"{ByCodeKey}:tmp:{tmpId}";
        try
        {
            const int batchSize = 500;
            var batch = new List<HashEntry>(batchSize);
            foreach (var kv in finalRaw)
            {
                ct.ThrowIfCancellationRequested();
                batch.Add(new HashEntry(kv.Key, kv.Value));
                if (batch.Count >= batchSize)
                {
                    await db.HashSetAsync(entriesTmp, batch.ToArray());
                    batch.Clear();
                }
            }
            if (batch.Count > 0)
            {
                await db.HashSetAsync(entriesTmp, batch.ToArray());
                batch.Clear();
            }

            foreach (var kv in byCode)
            {
                ct.ThrowIfCancellationRequested();
                batch.Add(new HashEntry(kv.Key, JsonSerializer.Serialize(kv.Value, JsonOpts)));
                if (batch.Count >= batchSize)
                {
                    await db.HashSetAsync(byCodeTmp, batch.ToArray());
                    batch.Clear();
                }
            }
            if (batch.Count > 0) await db.HashSetAsync(byCodeTmp, batch.ToArray());

            // 原子替换：两个新 key 同时切换到正式 key（空来源则删除正式 key）
            const string swapScript = @"
local function swap(tmp, dst)
  if redis.call('EXISTS', tmp) == 1 then
    redis.call('RENAME', tmp, dst)
  else
    redis.call('DEL', dst)
  end
end
swap(KEYS[1], KEYS[2])
swap(KEYS[3], KEYS[4])
return 1";
            await db.ScriptEvaluateAsync(swapScript, new RedisKey[] { entriesTmp, key, byCodeTmp, ByCodeKey });
        }
        catch
        {
            try { await db.KeyDeleteAsync(entriesTmp); } catch { }
            try { await db.KeyDeleteAsync(byCodeTmp); } catch { }
            throw;
        }

        result.Changed = true;
        return result;
    }

    private static bool SameContent(AvFileEntry a, AvFileEntry b) =>
        string.Equals(a.Code, b.Code, StringComparison.Ordinal) &&
        string.Equals(a.FileName, b.FileName, StringComparison.Ordinal) &&
        a.FileSize == b.FileSize &&
        string.Equals(a.Path, b.Path, StringComparison.Ordinal) &&
        string.Equals(a.DriveLetter, b.DriveLetter, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.FolderName, b.FolderName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Source, b.Source, StringComparison.OrdinalIgnoreCase);

    /// <summary>按盘符统计某来源现有条目数（用于扫描前的空结果保护）；Redis 不可用时返回 null。</summary>
    public async Task<Dictionary<char, int>?> GetDriveCountsAsync(string source)
    {
        var db = GetDb();
        if (db == null) return null;
        try
        {
            var all = await db.HashGetAllAsync(EntriesKey(source));
            var counts = new Dictionary<char, int>();
            foreach (var kv in all)
            {
                try
                {
                    var e = JsonSerializer.Deserialize<AvFileEntry>(kv.Value.ToString(), JsonOpts);
                    if (e == null || string.IsNullOrEmpty(e.DriveLetter)) continue;
                    var d = e.DriveLetter[0];
                    counts[d] = counts.TryGetValue(d, out var c) ? c + 1 : 1;
                }
                catch { /* 跳过损坏值 */ }
            }
            return counts;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取某来源全部条目（报表用）。Redis 未配置/读取失败时抛异常，避免把失败当成空报表。</summary>
    public async Task<List<AvFileEntry>> GetEntriesAsync(string source)
    {
        var db = GetDb() ?? throw new InvalidOperationException("Redis 未配置或不可达");
        try
        {
            var all = await db.HashGetAllAsync(EntriesKey(source));
            var list = new List<AvFileEntry>(all.Length);
            foreach (var kv in all)
            {
                try
                {
                    var e = JsonSerializer.Deserialize<AvFileEntry>(kv.Value.ToString(), JsonOpts);
                    if (e != null) list.Add(e);
                }
                catch { /* 跳过损坏值 */ }
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取 Redis avfiles 条目失败（{Source}）", source);
            throw;
        }
    }

    public async Task UpdateMetaAsync(AvFileSyncMeta meta)
    {
        var db = GetDb();
        if (db == null) return;
        try
        {
            await db.HashSetAsync(MetaKey, meta.Source.ToLowerInvariant(), JsonSerializer.Serialize(meta, JsonOpts));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入 avfiles meta 失败（{Source}）", meta.Source);
        }
    }

    public async Task<AvFileSyncMeta?> GetMetaAsync(string source)
    {
        var db = GetDb();
        if (db == null) return null;
        try
        {
            var v = await db.HashGetAsync(MetaKey, source.ToLowerInvariant());
            if (!v.HasValue) return null;
            return JsonSerializer.Deserialize<AvFileSyncMeta>(v.ToString(), JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public async Task<AvFileIndexStatus> GetStatusAsync()
    {
        var status = new AvFileIndexStatus();
        var db = GetDb();
        if (db == null)
        {
            status.RedisConnected = false;
            status.Error = "Redis 未配置或不可达";
            return status;
        }
        try
        {
            status.RedisConnected = true;
            status.ByCodeCount = await db.HashLengthAsync(ByCodeKey);
            var metas = await db.HashGetAllAsync(MetaKey);
            foreach (var source in AvFileSources.All)
            {
                AvFileSyncMeta? meta = null;
                var mv = metas.FirstOrDefault(kv => string.Equals(kv.Name.ToString(), source, StringComparison.OrdinalIgnoreCase));
                if (!mv.Equals(default(KeyValuePair<RedisValue, RedisValue>)) && mv.Value.HasValue)
                {
                    try { meta = JsonSerializer.Deserialize<AvFileSyncMeta>(mv.Value.ToString(), JsonOpts); } catch { }
                }
                status.Sources[source] = new AvFileSourceStatus
                {
                    Count = await db.HashLengthAsync(EntriesKey(source)),
                    Meta = meta
                };
            }
        }
        catch (Exception ex)
        {
            status.RedisConnected = false;
            status.Error = ex.Message;
        }
        return status;
    }
}
