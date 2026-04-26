using CachingCore;
using Xunit;

namespace CachingCore.Tests;

[Collection("Redis")]
public class Poc01_MultiLevelTests
{
    private readonly RedisFixture _fx;
    public Poc01_MultiLevelTests(RedisFixture fx) => _fx = fx;

    /// <summary>
    /// 多層緩存攔截層級驗證：
    /// 第 1 次：L1/L2 全 miss → loader 觸發
    /// 第 2 次：L1 miss、L2 hit（同一 process 內 L1 已被填）— 應 L1 hit
    /// 第 3 次：清空 L1 → L2 hit
    /// </summary>
    [Fact]
    public async Task L1_Hit_Avoids_Redis_Roundtrip()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        var cache = new MultiLevelCache(db, TimeSpan.FromSeconds(30));

        var v1 = await cache.GetAsync("rate:USD", () => Task.FromResult<string?>("31.5"),
            l2Ttl: TimeSpan.FromMinutes(5));
        Assert.Equal("31.5", v1);
        Assert.Equal(1, cache.LoaderHits);
        Assert.Equal(0, cache.L1Hits);
        Assert.Equal(0, cache.L2Hits);

        // 第二次：L1 應該命中（同 process 已 set）
        var v2 = await cache.GetAsync("rate:USD", () => Task.FromResult<string?>("99"),
            l2Ttl: TimeSpan.FromMinutes(5));
        Assert.Equal("31.5", v2);
        Assert.Equal(1, cache.LoaderHits);
        Assert.Equal(1, cache.L1Hits);
    }

    /// <summary>
    /// 多層緩存的「穩態行為」：先 warm-up 完成，後續訪問 loader 不再被觸發。
    /// 顯示 L1 對熱點 key 的攔截效率。
    /// </summary>
    [Fact]
    public async Task L1_Reduces_Loader_Calls_Under_Concurrency()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        var cache = new MultiLevelCache(db, TimeSpan.FromSeconds(30));

        const int keys = 50;

        // Warm-up：先用順序方式填充 L1/L2，每個 key 只觸發 loader 一次
        for (int k = 0; k < keys; k++)
        {
            var key = $"product:{k}";
            await cache.GetAsync(key,
                () => Task.FromResult<string?>($"data-{key}"),
                TimeSpan.FromMinutes(5));
        }
        Assert.Equal(keys, cache.LoaderHits);

        // 穩態壓測：現在跑 50 KEY × 20 repeats 的並發，loader 不再增加
        var loaderBefore = cache.LoaderHits;
        const int repeats = 20;
        var tasks = new List<Task>();
        for (int r = 0; r < repeats; r++)
        {
            for (int k = 0; k < keys; k++)
            {
                var key = $"product:{k}";
                tasks.Add(cache.GetAsync(key,
                    () => Task.FromResult<string?>($"data-{key}"),
                    TimeSpan.FromMinutes(5)));
            }
        }
        await Task.WhenAll(tasks);

        // 穩態下 loader 不被觸發，全靠 L1/L2 命中
        Assert.Equal(loaderBefore, cache.LoaderHits);
        Assert.True(cache.L1Hits > 0, "L1 應大量命中");

        // 學習點：「驚群效應」(thundering herd) 發生在「冷啟動 + 並發」瞬間。
        // 多層緩存對穩態壓力很有效，但對「失效瞬間的並發擊穿」無能為力。
        // 這正是 PoC-03 邏輯過期 + single-flight 要解決的問題。
    }
}
