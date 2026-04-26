using CachingCore;
using StackExchange.Redis;
using Xunit;

namespace CachingCore.Tests;

[Collection("Redis")]
public class Poc05_InventoryTests
{
    private readonly RedisFixture _fx;
    public Poc05_InventoryTests(RedisFixture fx) => _fx = fx;

    /// <summary>
    /// 反例：先 GET 再 DECR 兩次往返，1000 併發、庫存 100 件、每人 1 件
    /// 會導致庫存變為負數 (race condition / TOCTOU)。
    /// </summary>
    [Fact]
    public async Task NaiveGetThenDecr_OversellsUnderConcurrency()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        var key = "inventory:naive";
        await db.StringSetAsync(key, 100);

        var success = 0;
        async Task TryDeduct()
        {
            var cur = (int)await db.StringGetAsync(key);
            if (cur > 0)
            {
                // 想像在這裡有 thread-switch — 多個 thread 都看到 cur > 0 就 DECR
                await db.StringDecrementAsync(key);
                Interlocked.Increment(ref success);
            }
        }

        var tasks = Enumerable.Range(0, 1000).Select(_ => TryDeduct()).ToArray();
        await Task.WhenAll(tasks);

        var remaining = (int)await db.StringGetAsync(key);
        // 證明不安全：success > 100 (超賣) 或 remaining < 0
        Assert.True(success > 100 || remaining < 0,
            $"預期超賣：success={success}, remaining={remaining}");
    }

    /// <summary>
    /// 正例：Lua Script 原子扣減 — 1000 併發庫存 100，剛好 100 成功，餘額 = 0。
    /// </summary>
    [Fact]
    public async Task LuaAtomicDeduct_NoOversell_UnderHighConcurrency()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        var key = "inventory:lua";
        await db.StringSetAsync(key, 100);

        var success = 0;
        var insufficient = 0;
        async Task TryDeduct()
        {
            var r = (long)await db.ScriptEvaluateAsync(
                InventoryScripts.Deduct,
                new RedisKey[] { key },
                new RedisValue[] { 1 });
            if (r >= 0) Interlocked.Increment(ref success);
            else if (r == -1) Interlocked.Increment(ref insufficient);
        }

        var tasks = Enumerable.Range(0, 1000).Select(_ => TryDeduct()).ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(100, success);
        Assert.Equal(900, insufficient);
        Assert.Equal(0, (int)await db.StringGetAsync(key));
    }

    /// <summary>
    /// 冪等扣減：同一 requestId 重試 5 次，只實際扣減一次。
    /// </summary>
    [Fact]
    public async Task IdempotentDeduct_SameRequestId_DeductsOnce()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        var key = "inventory:idempotent";
        await db.StringSetAsync(key, 100);
        var idemKey = "deduct:idem:req-001";

        var results = new List<long>();
        for (int i = 0; i < 5; i++)
        {
            var r = (long)await db.ScriptEvaluateAsync(
                InventoryScripts.IdempotentDeduct,
                new RedisKey[] { key, idemKey },
                new RedisValue[] { 10, 60 });
            results.Add(r);
        }

        // 第一次成功扣 10 → 剩 90；後 4 次返回 -3 (重複)
        Assert.Equal(90, results[0]);
        Assert.All(results.Skip(1), r => Assert.Equal(-3, r));
        Assert.Equal(90, (int)await db.StringGetAsync(key));
    }

    /// <summary>
    /// 庫存不足返回 -1，已存在的庫存 Key 不被破壞。
    /// </summary>
    [Fact]
    public async Task LuaDeduct_InsufficientStock_ReturnsMinusOne()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        var key = "inventory:low";
        await db.StringSetAsync(key, 5);

        var r = (long)await db.ScriptEvaluateAsync(
            InventoryScripts.Deduct,
            new RedisKey[] { key },
            new RedisValue[] { 10 });
        Assert.Equal(-1, r);
        Assert.Equal(5, (int)await db.StringGetAsync(key)); // 沒被扣
    }

    /// <summary>
    /// Outbox 模式：扣減成功後將事件寫入 Redis List 模擬 outbox，背景 worker 消費。
    /// 驗證最終一致：所有成功扣減都有 outbox 紀錄。
    /// </summary>
    [Fact]
    public async Task OutboxPattern_RecordsAll_SuccessfulDeductions()
    {
        var db = _fx.Db;
        await db.ExecuteAsync("FLUSHDB");
        var stock = "inventory:outbox";
        var outbox = "outbox:deductions";
        await db.StringSetAsync(stock, 50);

        const int n = 200;
        var tasks = Enumerable.Range(0, n).Select(async i =>
        {
            // 用 Lua 同時做扣減 + outbox push (原子)
            const string lua = @"
local cur = tonumber(redis.call('GET', KEYS[1]))
if cur == nil then return -2 end
if cur < tonumber(ARGV[1]) then return -1 end
local rem = redis.call('DECRBY', KEYS[1], ARGV[1])
redis.call('RPUSH', KEYS[2], ARGV[2])
return rem
";
            return (long)await db.ScriptEvaluateAsync(lua,
                new RedisKey[] { stock, outbox },
                new RedisValue[] { 1, $"req-{i}" });
        }).ToArray();

        var results = await Task.WhenAll(tasks);
        var successCount = results.Count(r => r >= 0);
        var outboxLen = await db.ListLengthAsync(outbox);

        Assert.Equal(50, successCount);
        Assert.Equal(50, outboxLen); // outbox 與成功扣減精確一致
        Assert.Equal(0, (int)await db.StringGetAsync(stock));
    }
}
