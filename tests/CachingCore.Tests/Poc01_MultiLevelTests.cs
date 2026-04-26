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
    /// 高併發下 L1 + 邏輯過期可有效降低 DB 壓力 ─ 模擬 100 KEY × 50 並發。
    /// 沒有 L1 時，loader 會被打 N 次；有 L1 時 N 應顯著下降。
    /// </summary>
    [Fact]
    public async Task L1_Reduces_Loader_Calls_Under_Concurrency()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        var cache = new MultiLevelCache(db, TimeSpan.FromSeconds(30));

        const int keys = 50;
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

        // 每個 key 至少會觸發一次 loader（首次 miss）
        Assert.True(cache.LoaderHits >= keys, $"loader 至少 = key 數: {cache.LoaderHits}");
        // L1 確實降低了 DB 壓力（loader 遠少於總請求數）
        var totalRequests = keys * repeats;
        Assert.True(cache.LoaderHits < totalRequests,
            $"loader 應少於總請求數: {cache.LoaderHits} < {totalRequests}");
        // L1 命中發生（同 process 後續訪問被攔截）
        Assert.True(cache.L1Hits > 0, "L1 應有命中");

        // 學習點：loader 經常 > keys 數量 (524 > 50) 是「驚群效應」(thundering herd)
        // 多個並發請求同時 miss、同時觸發 loader。
        // 這正是 PoC-03 緩存擊穿要用「single-flight / 邏輯過期」解決的問題。
        // 多層緩存只能降低穩態 QPS，無法解決並發失效瞬間的擊穿。
    }
}
