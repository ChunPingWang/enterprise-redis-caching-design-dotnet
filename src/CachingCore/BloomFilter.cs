using System.Security.Cryptography;
using System.Text;

namespace CachingCore;

/// <summary>
/// 簡易 Bloom Filter（in-memory）。
/// 教學重點：m, k 計算公式 + No False Negative 的特性。
/// 生產環境應使用 RedisBloom (BF.* 指令) 跨 process 共享。
/// </summary>
public sealed class BloomFilter
{
    private readonly byte[] _bits;
    private readonly int _bitCount;
    private readonly int _hashCount;

    public int BitCount => _bitCount;
    public int HashCount => _hashCount;

    /// <param name="expectedItems">n: 預期元素數量</param>
    /// <param name="falsePositiveRate">p: 誤判率，例如 0.01 = 1%</param>
    public BloomFilter(long expectedItems, double falsePositiveRate)
    {
        // m = -n * ln(p) / (ln 2)^2
        var m = (int)Math.Ceiling(-expectedItems * Math.Log(falsePositiveRate)
            / (Math.Log(2) * Math.Log(2)));
        // k = (m/n) * ln 2
        var k = (int)Math.Round((double)m / expectedItems * Math.Log(2));
        _bitCount = Math.Max(8, m);
        _hashCount = Math.Max(1, k);
        _bits = new byte[(_bitCount + 7) / 8];
    }

    public void Add(string item)
    {
        foreach (var idx in HashIndices(item))
            _bits[idx >> 3] |= (byte)(1 << (idx & 7));
    }

    /// <summary>True = 可能存在; False = 一定不存在 (No False Negative)。</summary>
    public bool MightContain(string item)
    {
        foreach (var idx in HashIndices(item))
            if ((_bits[idx >> 3] & (1 << (idx & 7))) == 0)
                return false;
        return true;
    }

    private IEnumerable<int> HashIndices(string item)
    {
        // 雙重 Hash 推導 k 個位置 (Kirsch–Mitzenmacher technique)
        var bytes = Encoding.UTF8.GetBytes(item);
        var sha = SHA256.HashData(bytes);
        var h1 = BitConverter.ToUInt64(sha, 0);
        var h2 = BitConverter.ToUInt64(sha, 8);
        for (int i = 0; i < _hashCount; i++)
        {
            var combined = unchecked(h1 + (ulong)i * h2);
            yield return (int)(combined % (ulong)_bitCount);
        }
    }
}
