using StackExchange.Redis;
using Xunit;

namespace CachingCore.Tests;

[Collection("Redis")]
public class Poc07_PitfallsTests
{
    private readonly RedisFixture _fx;
    public Poc07_PitfallsTests(RedisFixture fx) => _fx = fx;

    /// <summary>
    /// 坑 1：Big Key — DEL 同步阻塞 vs UNLINK 非阻塞，兩者最後結果相同。
    /// 重點是學會「為什麼生產要用 UNLINK」— 對 List/Hash 大量元素特別明顯。
    /// </summary>
    [Fact]
    public async Task BigKey_HashWithManyFields_UseUnlink()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");

        // 建立 50000 fields 的 Hash (Big Hash Key)
        var entries = Enumerable.Range(0, 50_000)
            .Select(i => new HashEntry($"f{i}", $"v{i}")).ToArray();
        await db.HashSetAsync("big:hash", entries);

        var len = await db.HashLengthAsync("big:hash");
        Assert.Equal(50_000, len);

        var swDel = System.Diagnostics.Stopwatch.StartNew();
        await db.ExecuteAsync("UNLINK", "big:hash");
        swDel.Stop();

        Assert.False(await db.KeyExistsAsync("big:hash"));
        // UNLINK 對客戶端應該是毫秒級返回（背景 thread 真正回收）
        Assert.True(swDel.ElapsedMilliseconds < 100,
            $"UNLINK 應毫秒級返回，實際 {swDel.ElapsedMilliseconds}ms");
    }

    /// <summary>
    /// 坑 2：Hot Key — L1 (in-process MemoryCache) 攔截後，Redis 真正收到的 QPS 大幅下降。
    /// 先 warm-up 將 L1 填好，再壓測並驗證 loader 完全不觸發。
    /// </summary>
    [Fact]
    public async Task HotKey_L1Cache_ReducesRedisQps()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        await db.StringSetAsync("hot:key", "fixed-value");

        var cache = new CachingCore.MultiLevelCache(db, TimeSpan.FromSeconds(5));

        // Warm-up — 一次順序呼叫，loader 觸發 0 次（L2 已有值）
        await cache.GetAsync("hot:key",
            () => Task.FromResult<string?>("from-db"),
            TimeSpan.FromMinutes(5));
        Assert.Equal(0, cache.LoaderHits);
        Assert.Equal(1, cache.L2Hits);

        // 並發壓測 10000 請求 — 全部 L1 命中
        const int requests = 10_000;
        var tasks = Enumerable.Range(0, requests).Select(_ =>
            cache.GetAsync("hot:key", () => Task.FromResult<string?>("from-db"),
                TimeSpan.FromMinutes(5))).ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(0, cache.LoaderHits); // loader 完全不被觸發
        Assert.True(cache.L1Hits >= requests * 0.99,
            $"L1 命中率應 ≥ 99%，實際 {cache.L1Hits}/{requests}");
    }

    /// <summary>
    /// 坑 3：持久化策略 — 透過 BGSAVE 觀察 fork 不阻塞 client（async）。
    /// 教學重點是「fsync = always vs everysec vs no」的 RPO 取捨，
    /// 這裡只驗證 BGSAVE 機制本身可用且非阻塞。
    /// </summary>
    [Fact]
    public async Task Persistence_BgSave_IsAsync_DoesNotBlock()
    {
        var db = _fx.Db;
        var server = _fx.Connection.GetServer(_fx.Connection.GetEndPoints()[0]);
        await db.ExecuteAsync("FLUSHDB");

        for (int i = 0; i < 1000; i++)
            await db.StringSetAsync($"persist:{i}", $"v{i}");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await server.ExecuteAsync("BGSAVE");
        }
        catch (RedisServerException ex) when (ex.Message.Contains("Background save already in progress"))
        {
            // 上次測試殘留的 BGSAVE 還在跑，這也是非阻塞的證明
        }
        sw.Stop();

        // BGSAVE 應該立即返回
        Assert.True(sw.ElapsedMilliseconds < 500,
            $"BGSAVE 應立即返回，實際 {sw.ElapsedMilliseconds}ms");

        // 期間仍可正常讀寫
        await db.StringSetAsync("during-bgsave", "ok");
        Assert.Equal("ok", (string?)await db.StringGetAsync("during-bgsave"));
    }

    /// <summary>
    /// 坑 4：主從複製延遲導致 Read-After-Write 不一致 — 概念測試。
    /// 在單節點下我們用 WAIT 命令模擬「等待 N 個 replica 確認」。
    /// 沒有 replica 時 WAIT 立即返回 0。
    /// </summary>
    [Fact]
    public async Task ReadAfterWrite_Wait_NumReplicas_BehaviorOnSingleNode()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        await db.StringSetAsync("balance:101", "1000");

        // WAIT numreplicas timeout
        // 單節點無 replica → 應立即返回 0
        var ack = (long)await db.ExecuteAsync("WAIT", "1", "100");
        Assert.Equal(0, ack); // 0 個 replica 確認 (因為沒有 replica)

        // 在生產：寫入後 await db.WAIT(N, timeout) 確認 N 個 replica 已同步
        // 之後讀 replica 是安全的（不會讀到舊資料）
    }

    /// <summary>
    /// 坑 5：Pipeline 分批 vs 一次性大批量。
    /// 1 萬個 SET 用 batch 比逐筆快很多，但需控制 batch size 避免記憶體爆炸。
    /// </summary>
    [Fact]
    public async Task Pipeline_BatchedExecution_ShouldSucceed()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");

        const int total = 10_000;
        const int batchSize = 500;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int start = 0; start < total; start += batchSize)
        {
            var batch = db.CreateBatch();
            var tasks = new List<Task>();
            for (int i = start; i < Math.Min(start + batchSize, total); i++)
                tasks.Add(batch.StringSetAsync($"pipe:{i}", $"v{i}"));
            batch.Execute();
            await Task.WhenAll(tasks);
        }
        sw.Stop();

        var size = (long)await db.ExecuteAsync("DBSIZE");
        Assert.Equal(total, size);
        // 10000 個分批 SET 應該很快（< 5s）
        Assert.True(sw.ElapsedMilliseconds < 5000,
            $"10000 個 batched SET 應 < 5s，實際 {sw.ElapsedMilliseconds}ms");
    }

    /// <summary>
    /// Pipeline 邏輯錯誤：中途 set 一個有問題的 key (例如使用 INCR 在 string non-numeric)，
    /// 不會回滾整批，而是該命令獨立失敗，其他成功。
    /// （Pipeline 不是事務）
    /// </summary>
    [Fact]
    public async Task Pipeline_IsNotTransaction_PartialFailureAllowed()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        await db.StringSetAsync("not-a-number", "hello");

        var batch = db.CreateBatch();
        var t1 = batch.StringSetAsync("ok:1", "1");
        var t2 = batch.StringIncrementAsync("not-a-number"); // 預期失敗
        var t3 = batch.StringSetAsync("ok:2", "2");
        batch.Execute();

        await Task.WhenAll(Task.WhenAny(t1).ContinueWith(_ => { }),
                            Task.WhenAny(t2).ContinueWith(_ => { }),
                            Task.WhenAny(t3).ContinueWith(_ => { }));

        Assert.True(t1.IsCompletedSuccessfully);
        Assert.True(t2.IsFaulted); // INCR on non-number 失敗
        Assert.True(t3.IsCompletedSuccessfully); // 不被 t2 影響

        Assert.Equal("1", (string?)await db.StringGetAsync("ok:1"));
        Assert.Equal("2", (string?)await db.StringGetAsync("ok:2"));
        Assert.Equal("hello", (string?)await db.StringGetAsync("not-a-number"));
    }
}
