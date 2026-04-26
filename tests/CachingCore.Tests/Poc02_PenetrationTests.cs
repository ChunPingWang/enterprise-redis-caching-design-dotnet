using CachingCore;
using Xunit;

namespace CachingCore.Tests;

[Collection("Redis")]
public class Poc02_PenetrationTests
{
    private readonly RedisFixture _fx;
    public Poc02_PenetrationTests(RedisFixture fx) => _fx = fx;

    /// <summary>
    /// 反例：「快取空值」面對隨機 Key 攻擊無效。
    /// 攻擊者每次用不同 SKU，快取空值表毫無命中，全部穿透 DB。
    /// </summary>
    [Fact]
    public async Task CacheNullValue_FailsAgainst_RandomKeyAttack()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");

        var dbHits = 0;
        async Task<string?> Lookup(string sku)
        {
            // 1. 查 Redis 是否快取了空值
            var cached = await db.StringGetAsync($"product:{sku}");
            if (cached.HasValue) return cached == "" ? null : cached.ToString();

            // 2. miss → 查 DB（DB 也沒有）
            Interlocked.Increment(ref dbHits);
            // 3. 寫入空值快取
            await db.StringSetAsync($"product:{sku}", "", TimeSpan.FromMinutes(1));
            return null;
        }

        // 攻擊者每次用「不同的隨機 SKU」
        for (int i = 0; i < 1000; i++)
            await Lookup($"attack-{Guid.NewGuid():N}");

        Assert.Equal(1000, dbHits); // 每次都穿透
    }

    /// <summary>
    /// 正例：Bloom Filter 對不存在 Key 100% 攔截，DB hits = 0。
    /// </summary>
    [Fact]
    public async Task BloomFilter_Blocks_AllNonExistentKeys()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");

        // 假設合法 SKU 集合（DB 中存在的 5000 筆）
        var legitSkus = Enumerable.Range(0, 5000).Select(i => $"sku-{i:D6}").ToArray();
        var bloom = new BloomFilter(legitSkus.Length, 0.005);
        foreach (var s in legitSkus) bloom.Add(s);

        var dbHits = 0;
        async Task<string?> Lookup(string sku)
        {
            // 1. Bloom Filter 前置攔截
            if (!bloom.MightContain(sku)) return null;

            // 2. 查 Redis
            var cached = await db.StringGetAsync($"product:{sku}");
            if (cached.HasValue) return cached;

            // 3. 查 DB
            Interlocked.Increment(ref dbHits);
            return null;
        }

        for (int i = 0; i < 1000; i++)
            await Lookup($"attack-{Guid.NewGuid():N}");

        // FP 率 0.5%，1000 次中可能 ~5 次穿透，但通常 << 1000
        Assert.True(dbHits < 50, $"DB 穿透 {dbHits} 次，應 << 1000");
    }

    /// <summary>
    /// Bloom Filter 核心特性：No False Negative。
    /// 所有已加入的 Key，MightContain 必為 true。
    /// </summary>
    [Fact]
    public void BloomFilter_NoFalseNegative_OnExistingKeys()
    {
        var bloom = new BloomFilter(10_000, 0.01);
        var keys = Enumerable.Range(0, 10_000).Select(i => $"acct-{i}").ToArray();
        foreach (var k in keys) bloom.Add(k);

        foreach (var k in keys)
            Assert.True(bloom.MightContain(k), $"已加入的 Key 必須命中: {k}");
    }

    /// <summary>
    /// FP 率符合配置：n=10000, p=0.01 → 觀察實測 FP 率應 ≤ p × 2 (放寬 buffer)
    /// </summary>
    [Fact]
    public void BloomFilter_FalsePositiveRate_WithinBound()
    {
        const int n = 10_000;
        const double p = 0.01;
        var bloom = new BloomFilter(n, p);
        var inSet = new HashSet<string>();
        for (int i = 0; i < n; i++)
        {
            var k = $"item-{i}";
            bloom.Add(k);
            inSet.Add(k);
        }

        int fp = 0, trials = 100_000;
        for (int i = 0; i < trials; i++)
        {
            var probe = $"probe-{i}";
            if (!inSet.Contains(probe) && bloom.MightContain(probe)) fp++;
        }
        var rate = (double)fp / trials;
        Assert.True(rate < p * 2, $"FP 實測率 {rate:P3} 應 < 設定 {p:P3} × 2");
    }

    /// <summary>
    /// ID 格式校驗在閘道層攔截，連 Bloom Filter 都不查。
    /// </summary>
    [Theory]
    [InlineData("AB12345678", true)]   // 製造業料號格式
    [InlineData("ab12345678", false)]
    [InlineData("AB1234567", false)]   // 長度不對
    [InlineData("AB123456789", false)]
    [InlineData("", false)]
    public void GatewayLevel_FormatCheck(string partNo, bool expected)
    {
        var ok = System.Text.RegularExpressions.Regex.IsMatch(
            partNo, @"^[A-Z]{2}[0-9]{8}$");
        Assert.Equal(expected, ok);
    }
}
