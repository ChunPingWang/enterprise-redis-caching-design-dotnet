using StackExchange.Redis;

namespace CachingCore;

/// <summary>
/// PoC-03：兩種解決緩存擊穿的策略，方便測試對比。
/// </summary>
public static class CacheBreakdownStrategies
{
    /// <summary>
    /// 初學者：分散式鎖。Cache miss 時 SETNX 搶鎖，未搶到的自旋等待。
    /// 缺陷：高併發下 999 個阻塞等 1 個。
    /// </summary>
    public static async Task<string> WithDistributedLock(
        IDatabase db, string key, Func<Task<string>> loader,
        TimeSpan ttl, CancellationToken ct = default)
    {
        var cached = await db.StringGetAsync(key);
        if (cached.HasValue) return cached!;

        var lockKey = "lock:" + key;
        while (!ct.IsCancellationRequested)
        {
            var got = await db.StringSetAsync(lockKey, "1",
                TimeSpan.FromSeconds(10), When.NotExists);
            if (got)
            {
                try
                {
                    cached = await db.StringGetAsync(key); // double-check
                    if (cached.HasValue) return cached!;
                    var fresh = await loader();
                    await db.StringSetAsync(key, fresh, ttl);
                    return fresh;
                }
                finally
                {
                    await db.KeyDeleteAsync(lockKey);
                }
            }

            // 沒搶到 → 自旋等待
            await Task.Delay(20, ct);
            cached = await db.StringGetAsync(key);
            if (cached.HasValue) return cached!;
        }
        throw new OperationCanceledException();
    }

    /// <summary>
    /// 工程級：邏輯過期 + 非同步重建 (stale-while-revalidate)。
    /// 所有請求立即返回；只有搶到 lock 的觸發背景重建。
    /// </summary>
    public static async Task<string?> WithLogicalExpiry(
        IDatabase db, string key, Func<Task<string>> loader,
        TimeSpan logicalTtl)
    {
        var raw = await db.StringGetAsync(key);
        var entry = LogicalCacheEntry<string>.FromJson(raw);
        if (entry is null) return null;

        if (!entry.IsLogicallyExpired(DateTimeOffset.UtcNow))
            return entry.Data;

        var lockKey = "rebuild:" + key;
        var got = await db.StringSetAsync(lockKey, "1",
            TimeSpan.FromSeconds(30), When.NotExists);
        if (got)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var fresh = await loader();
                    var ne = new LogicalCacheEntry<string>(fresh,
                        DateTimeOffset.UtcNow.Add(logicalTtl));
                    await db.StringSetAsync(key, ne.ToJson());
                }
                finally { await db.KeyDeleteAsync(lockKey); }
            });
        }
        return entry.Data; // 立即返回 stale
    }
}
