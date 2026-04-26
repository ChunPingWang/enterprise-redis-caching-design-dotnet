using Microsoft.Extensions.Caching.Memory;
using StackExchange.Redis;

namespace CachingCore;

/// <summary>
/// 多層緩存：L1 in-process (MemoryCache) + L2 Redis。
/// 命中順序：L1 -> L2 -> Loader (DB)。
/// 統計欄位讓測試從觀察「DB hit / L1 hit / L2 hit」來學習行為。
/// </summary>
public sealed class MultiLevelCache
{
    private readonly IMemoryCache _l1;
    private readonly IDatabase _l2;
    private readonly TimeSpan _l1Ttl;

    public int L1Hits;
    public int L2Hits;
    public int LoaderHits;

    public MultiLevelCache(IDatabase l2, TimeSpan l1Ttl)
    {
        _l1 = new MemoryCache(new MemoryCacheOptions());
        _l2 = l2;
        _l1Ttl = l1Ttl;
    }

    public async Task<string?> GetAsync(string key, Func<Task<string?>> loader,
        TimeSpan l2Ttl)
    {
        if (_l1.TryGetValue<string>(key, out var v1) && v1 is not null)
        {
            Interlocked.Increment(ref L1Hits);
            return v1;
        }

        var raw = await _l2.StringGetAsync(key);
        if (raw.HasValue)
        {
            Interlocked.Increment(ref L2Hits);
            _l1.Set(key, (string)raw!, _l1Ttl);
            return raw;
        }

        Interlocked.Increment(ref LoaderHits);
        var fresh = await loader();
        if (fresh is not null)
        {
            await _l2.StringSetAsync(key, fresh, l2Ttl);
            _l1.Set(key, fresh, _l1Ttl);
        }
        return fresh;
    }
}
