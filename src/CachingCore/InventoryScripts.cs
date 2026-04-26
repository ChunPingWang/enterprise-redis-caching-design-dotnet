namespace CachingCore;

public static class InventoryScripts
{
    /// <summary>原子扣減：返回剩餘庫存（≥0），-1 = 庫存不足，-2 = Key 不存在。</summary>
    public const string Deduct = @"
local current = tonumber(redis.call('GET', KEYS[1]))
if current == nil then return -2 end
if current < tonumber(ARGV[1]) then return -1 end
local remaining = redis.call('DECRBY', KEYS[1], ARGV[1])
return remaining
";

    /// <summary>冪等扣減：透過 idempotent key 防重複；-3 = 重複請求。</summary>
    public const string IdempotentDeduct = @"
if redis.call('EXISTS', KEYS[2]) == 1 then return -3 end
local current = tonumber(redis.call('GET', KEYS[1]))
if current == nil then return -2 end
if current < tonumber(ARGV[1]) then return -1 end
local remaining = redis.call('DECRBY', KEYS[1], ARGV[1])
redis.call('SET', KEYS[2], '1', 'EX', ARGV[2])
return remaining
";
}
