using System.Diagnostics;
using CachingCore;
using Xunit;

namespace CachingCore.Tests;

[Collection("Redis")]
public class Poc03_BreakdownTests
{
    private readonly RedisFixture _fx;
    public Poc03_BreakdownTests(RedisFixture fx) => _fx = fx;

    /// <summary>
    /// 分散式鎖：DB 只被打 1 次（鎖保護），但其他並發請求阻塞等待。
    /// 觀察 P99 latency 應該 ≥ DB 查詢時間。
    /// </summary>
    [Fact]
    public async Task DistributedLock_ProtectsDb_ButBlocksRequests()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");

        var dbHits = 0;
        Func<Task<string>> loader = async () =>
        {
            Interlocked.Increment(ref dbHits);
            await Task.Delay(200); // 模擬慢查詢
            return "gold:1900";
        };

        const int n = 100;
        var latencies = new long[n];

        var tasks = Enumerable.Range(0, n).Select(async i =>
        {
            var sw = Stopwatch.StartNew();
            var v = await CacheBreakdownStrategies.WithDistributedLock(
                db, "gold:price", loader, TimeSpan.FromMinutes(5));
            sw.Stop();
            latencies[i] = sw.ElapsedMilliseconds;
            Assert.Equal("gold:1900", v);
        }).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(1, dbHits);
        Array.Sort(latencies);
        var p99 = latencies[(int)(n * 0.99) - 1];
        // P99 ≥ DB 查詢時間 200ms（因為要等鎖持有者完成）
        Assert.True(p99 >= 150, $"分散式鎖 P99={p99}ms 應 ≥ ~200ms (受阻塞)");
    }

    /// <summary>
    /// 邏輯過期：DB 也只被打 1 次，但所有並發請求立即返回 stale data。
    /// 觀察 P99 latency 應該 << 200ms (不阻塞)。
    /// </summary>
    [Fact]
    public async Task LogicalExpiry_NonBlocking_ImmediateReturnStale()
    {
        var db = _fx.Db;
        var key = "gold:price";
        await db.ExecuteAsync("FLUSHDB");

        // 預熱 stale 資料 (邏輯已過期)
        var stale = new LogicalCacheEntry<string>("gold:1850",
            DateTimeOffset.UtcNow.AddSeconds(-10));
        await db.StringSetAsync(key, stale.ToJson());

        var dbHits = 0;
        Func<Task<string>> loader = async () =>
        {
            Interlocked.Increment(ref dbHits);
            await Task.Delay(200);
            return "gold:1900";
        };

        const int n = 100;
        var latencies = new long[n];
        var values = new string?[n];

        var tasks = Enumerable.Range(0, n).Select(async i =>
        {
            var sw = Stopwatch.StartNew();
            values[i] = await CacheBreakdownStrategies.WithLogicalExpiry(
                db, key, loader, TimeSpan.FromMinutes(5));
            sw.Stop();
            latencies[i] = sw.ElapsedMilliseconds;
        }).ToArray();

        await Task.WhenAll(tasks);

        // 所有請求立即拿到 stale
        Assert.All(values, v => Assert.Equal("gold:1850", v));
        Array.Sort(latencies);
        var p99 = latencies[(int)(n * 0.99) - 1];
        Assert.True(p99 < 100, $"邏輯過期 P99={p99}ms 應 << 200ms (無阻塞)");

        // 等背景重建完成
        for (int i = 0; i < 50; i++)
        {
            await Task.Delay(20);
            if (await db.KeyExistsAsync("rebuild:" + key) == false) break;
        }
        await Task.Delay(100);
        Assert.Equal(1, dbHits); // 只被打一次

        // 重建後資料更新
        var raw = await db.StringGetAsync(key);
        var fresh = LogicalCacheEntry<string>.FromJson(raw);
        Assert.Equal("gold:1900", fresh!.Data);
    }
}
