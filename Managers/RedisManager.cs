using CSRedis;
using Managers.Settings;
using System.Diagnostics;

namespace Managers;

public interface IRedisClient
{
    Task<bool> SetHashAsync(string key, string field, string value);
    Task<T> GetHashAsync<T>(string key, string field);
    Task<Dictionary<string, string>> GetHashAllAsync(string key);
    Task<bool> SetHashAndReplace(string key, string field, string value);
    Task<long> DeleteHashAsync(string key, string field);
    Task<bool> HExistsAsync(string key, string field);
    Task<bool> SetExpireAsync(string key, int seconds);
    Task<bool> DeleteAllKeyAsync(string key);
    Task<long> DelASync(string key);
    Task<T> GetASync<T>(string key);
    Task<bool> SetASync(string key, string value, int expire = -1, RedisExistence? redisExistence = null);
    Task<bool> SetHashWithExpireInSecondsAsync(string key, string field, string value, int seconds);
    Task<long> LPushAsync(string key, string value);
    Task<string> RPopLPushAsync(string source, string destination);
    Task<long> LRemAsync(string key, long count, string value);
    Task<long> LLenAsync(string key);
    Task<string[]> LRangeAsync(string key, long start, long stop);
}

public class RedisClient : IRedisClient
{
    private static readonly Lazy<CSRedisClient> _sharedClient = new(() =>
    {
        // 未配置 Redis（部署 appsettings 无 ConnectionString）时返回空引用，所有操作经
        // Execute/ExecuteAsync 的 try/catch 落 fallback：不会构造一个必然连接失败的 client，
        // 任何调用方（缓存写入等）都不会因此抛未处理异常。
        if (string.IsNullOrWhiteSpace(RedisSetting.ConnectionString))
        {
            return null;
        }
        return new CSRedisClient(RedisSetting.ConnectionString);
    });

    private readonly CSRedisClient _client;

    public RedisClient()
    {
        _client = _sharedClient.Value;
    }

    private static T Execute<T>(string operation, Func<T> action, T fallback = default)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RedisClient.{operation}] {ex.Message}");
            return fallback;
        }
    }

    private static async Task<T> ExecuteAsync<T>(string operation, Func<Task<T>> action, T fallback = default)
    {
        try
        {
            return await action();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RedisClient.{operation}] {ex.Message}");
            return fallback;
        }
    }

    public Task<T> GetASync<T>(string key) =>
        ExecuteAsync(nameof(GetASync), () => _client.GetAsync<T>(key));

    public Task<bool> SetASync(string key, string value, int expire = -1, RedisExistence? redisExistence = null) =>
        ExecuteAsync(nameof(SetASync), () => _client.SetAsync(key, value, expire, redisExistence));

    public Task<long> DelASync(string key) =>
        ExecuteAsync(nameof(DelASync), () => _client.DelAsync(key));

    public Task<T> GetHashAsync<T>(string key, string field) =>
        ExecuteAsync(nameof(GetHashAsync), () => _client.HGetAsync<T>(key, field));

    public Task<bool> SetHashAsync(string key, string field, string value) =>
        ExecuteAsync(nameof(SetHashAsync), () => _client.HSetAsync(key, field, value));

    public async Task<bool> SetHashWithExpireInSecondsAsync(string key, string field, string value, int seconds) =>
        await ExecuteAsync(nameof(SetHashWithExpireInSecondsAsync), async () =>
        {
            var ret = await _client.HSetAsync(key, field, value);
            await _client.ExpireAsync(key, seconds);
            return ret;
        });

    public Task<Dictionary<string, string>> GetHashAllAsync(string key) =>
        ExecuteAsync(nameof(GetHashAllAsync), () => _client.HGetAllAsync(key));

    public Task<bool> SetHashAndReplace(string key, string field, string value) =>
        ExecuteAsync(nameof(SetHashAndReplace), () => _client.HSetAsync(key, field, value));

    public Task<long> DeleteHashAsync(string key, string field) =>
        ExecuteAsync(nameof(DeleteHashAsync), () => _client.HDelAsync(key, field));

    public Task<bool> HExistsAsync(string key, string field) =>
        ExecuteAsync(nameof(HExistsAsync), () => _client.HExistsAsync(key, field));

    public Task<bool> SetExpireAsync(string key, int seconds) =>
        ExecuteAsync(nameof(SetExpireAsync), () => _client.ExpireAsync(key, seconds));

    public Task<bool> DeleteAllKeyAsync(string key) =>
        ExecuteAsync(nameof(DeleteAllKeyAsync), () => _client.DelAsync(key).ContinueWith(_ => true, TaskContinuationOptions.OnlyOnRanToCompletion));

    public Task<long> LPushAsync(string key, string value) =>
        ExecuteAsync(nameof(LPushAsync), () => _client.LPushAsync(key, value), 0L);

    public Task<string> RPopLPushAsync(string source, string destination) =>
        ExecuteAsync(nameof(RPopLPushAsync), () => _client.RPopLPushAsync(source, destination), (string)null);

    public Task<long> LRemAsync(string key, long count, string value) =>
        ExecuteAsync(nameof(LRemAsync), () => _client.LRemAsync(key, count, value), 0L);

    public Task<long> LLenAsync(string key) =>
        ExecuteAsync(nameof(LLenAsync), () => _client.LLenAsync(key), 0L);

    public Task<string[]> LRangeAsync(string key, long start, long stop) =>
        ExecuteAsync(nameof(LRangeAsync), () => _client.LRangeAsync(key, start, stop), Array.Empty<string>());
}
