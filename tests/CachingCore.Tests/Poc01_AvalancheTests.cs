using CachingCore;
using StackExchange.Redis;
using Xunit;

namespace CachingCore.Tests;

[Collection("Redis")]
public class Poc01_AvalancheTests
{
    private readonly RedisFixture _fx;
    public Poc01_AvalancheTests(RedisFixture fx) => _fx = fx;

    /// <summary>
    /// 反例驗證：初學者解法「隨機 TTL Jitter」面對 Redis 整體宕機/重啟（=全量失效）
    /// 完全無效。FLUSHDB 後不論 TTL 多少都同時消失。
    /// </summary>
    [Fact]
    public async Task RandomTtl_DoesNotProtect_AgainstFlushdb()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");

        var rng = new Random(42);
        for (int i = 0; i < 100; i++)
        {
            // 「隨機 TTL」: 基礎 600s + 隨機 0~300s
            var ttl = TimeSpan.FromSeconds(600 + rng.Next(0, 300));
            await db.StringSetAsync($"rate:{i}", $"v{i}", ttl);
        }

        // 寫入後全部存在
        var existsBefore = 0;
        for (int i = 0; i < 100; i++)
            if (await db.KeyExistsAsync($"rate:{i}")) existsBefore++;
        Assert.Equal(100, existsBefore);

        // Redis 整體失效（模擬宕機後重啟、無持久化）
        await db.ExecuteAsync("FLUSHDB");

        var existsAfter = 0;
        for (int i = 0; i < 100; i++)
            if (await db.KeyExistsAsync($"rate:{i}")) existsAfter++;

        Assert.Equal(0, existsAfter); // 證明：隨機 TTL 對全量失效完全無效
    }

    /// <summary>
    /// 正例驗證：邏輯過期 + 非同步預熱 — 即使「邏輯」過期，
    /// 物理 Key 仍然存在，所有並發請求立即拿到 stale data，
    /// 只有第一個搶到 rebuild lock 的觸發背景重建。DB 只被打 1 次。
    /// </summary>
    [Fact]
    public async Task LogicalExpiry_AsyncRebuild_DbHitOnce_UnderHighConcurrency()
    {
        var db = _fx.Db;
        var key = "rate:gold:concurrent";
        var lockKey = "rebuild_lock:" + key;
        await db.KeyDeleteAsync(key);
        await db.KeyDeleteAsync(lockKey);

        // 預熱：寫入「已邏輯過期」的舊資料（expireAt 在過去）
        var stale = new LogicalCacheEntry<decimal>(7.20m, DateTimeOffset.UtcNow.AddSeconds(-1));
        await db.StringSetAsync(key, stale.ToJson()); // 物理永不過期

        var dbHits = 0;
        async Task<decimal> LoadFromDb()
        {
            Interlocked.Increment(ref dbHits);
            await Task.Delay(50); // 模擬 DB 查詢耗時
            return 7.25m;
        }

        // 模擬 1000 個並發請求同時抵達邏輯過期 Key
        const int concurrency = 1000;
        var results = new decimal[concurrency];

        var tasks = Enumerable.Range(0, concurrency).Select(async i =>
        {
            var raw = await db.StringGetAsync(key);
            var entry = LogicalCacheEntry<decimal>.FromJson(raw);
            if (entry is null) { results[i] = -1; return; }

            if (!entry.IsLogicallyExpired(DateTimeOffset.UtcNow))
            {
                results[i] = entry.Data;
                return;
            }

            // 邏輯已過期 — 嘗試搶 rebuild lock
            var got = await db.StringSetAsync(lockKey, "1",
                expiry: TimeSpan.FromSeconds(30), when: When.NotExists);

            if (got)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var fresh = await LoadFromDb();
                        var newEntry = new LogicalCacheEntry<decimal>(
                            fresh, DateTimeOffset.UtcNow.AddMinutes(5));
                        await db.StringSetAsync(key, newEntry.ToJson());
                    }
                    finally
                    {
                        await db.KeyDeleteAsync(lockKey);
                    }
                });
            }
            // 不論搶到否，立即返回舊資料
            results[i] = entry.Data;
        }).ToArray();

        await Task.WhenAll(tasks);

        // 全部請求立即返回（沒有阻塞）
        Assert.All(results, r => Assert.Equal(7.20m, r));
        // DB 最多只被打一次（背景任務由首位搶到 lock 者觸發）
        // 由於背景任務是 fire-and-forget，等一下讓它跑完
        await Task.WhenAny(Task.Delay(500), Task.Run(async () =>
        {
            while (await db.KeyExistsAsync(lockKey)) await Task.Delay(20);
        }));
        Assert.Equal(1, dbHits);

        // 重建後 Redis 應有新資料
        var raw2 = await db.StringGetAsync(key);
        var entry2 = LogicalCacheEntry<decimal>.FromJson(raw2);
        Assert.Equal(7.25m, entry2!.Data);
    }
}
