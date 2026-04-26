using StackExchange.Redis;
using Xunit;

namespace CachingCore.Tests;

/// <summary>
/// PoC-04 Redis Cluster 測試。需先啟動 docker/cluster/docker-compose.yml。
/// 6 節點 (3M+3R)，端口 7001~7006。
/// </summary>
public class Poc04_ClusterTests : IAsyncLifetime
{
    private ConnectionMultiplexer _mux = null!;

    public async Task InitializeAsync()
    {
        var cfg = ConfigurationOptions.Parse(
            "127.0.0.1:7001,127.0.0.1:7002,127.0.0.1:7003,127.0.0.1:7004,127.0.0.1:7005,127.0.0.1:7006");
        cfg.AllowAdmin = true;
        cfg.AbortOnConnectFail = false;
        _mux = await ConnectionMultiplexer.ConnectAsync(cfg);
    }

    public Task DisposeAsync() { _mux.Dispose(); return Task.CompletedTask; }

    /// <summary>客戶端能識別出 3 個 Master 端點。</summary>
    [Fact]
    public void Cluster_HasThreeMasters()
    {
        var masters = _mux.GetEndPoints()
            .Select(ep => _mux.GetServer(ep))
            .Where(s => !s.IsReplica && s.IsConnected)
            .ToList();
        Assert.Equal(3, masters.Count);
    }

    /// <summary>16384 slot 完整覆蓋。任意 Key 寫入應成功並可讀回。</summary>
    [Fact]
    public async Task Cluster_AllSlotsCovered_WriteAndRead()
    {
        var db = _mux.GetDatabase();
        for (int i = 0; i < 200; i++)
        {
            var key = $"slot-test:{Guid.NewGuid():N}";
            await db.StringSetAsync(key, i.ToString());
            var v = await db.StringGetAsync(key);
            Assert.Equal(i.ToString(), v);
        }
    }

    /// <summary>
    /// Hash Tag：{...} 內的內容決定 slot。
    /// 使用相同 Tag 的 Key 必定在同一 slot，可進行多 Key 操作 (MGET, MULTI)。
    /// </summary>
    [Fact]
    public async Task HashTag_ColocatesKeys_IntoSameSlot()
    {
        var db = _mux.GetDatabase();
        const string tag = "{order:42}";
        var keys = new[] { $"{tag}:item:1", $"{tag}:item:2", $"{tag}:item:3" };

        for (int i = 0; i < keys.Length; i++)
            await db.StringSetAsync(keys[i], $"v{i}");

        // 跨 Slot 的 MGET 在 Cluster 模式會失敗；同 Slot 應成功
        var values = await db.StringGetAsync(keys.Select(k => (RedisKey)k).ToArray());
        Assert.Equal(3, values.Length);
        Assert.Equal("v0", (string?)values[0]);
        Assert.Equal("v1", (string?)values[1]);
        Assert.Equal("v2", (string?)values[2]);
    }

    /// <summary>
    /// 反例：跨 slot 的多 key 操作在 Cluster 模式會被拒絕。
    /// StackExchange.Redis 客戶端在送出前先攔截，避免無謂的 RTT。
    /// </summary>
    [Fact]
    public async Task CrossSlot_MultiKeyOp_IsRejected()
    {
        var db = _mux.GetDatabase();
        var keys = new RedisKey[]
        {
            "user:1:profile", "user:2:profile", "user:3:profile",
            "user:4:profile", "user:5:profile"
        };

        var ex = await Record.ExceptionAsync(() => db.StringGetAsync(keys));
        Assert.NotNull(ex);
        // SE.Redis client 訊息：「Multi-key operations must involve a single slot」
        // 或 server 訊息：「CROSSSLOT」 — 任一即可
        var msg = ex!.Message;
        Assert.True(
            msg.Contains("single slot", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("CROSSSLOT", StringComparison.OrdinalIgnoreCase),
            $"應為跨 slot 拒絕訊息，實際: {msg}");
    }

    /// <summary>
    /// 觸發 CLUSTER FAILOVER (graceful)，驗證 replica 升為 master。
    /// 直接查 INFO replication 的 role 欄位（SE.Redis IsReplica 是連線時快取，failover 後不會更新）。
    /// </summary>
    [Fact]
    public async Task ClusterFailover_ReplicaPromoted_ToMaster()
    {
        // 找出當下角色為 slave 的節點
        IServer? targetReplica = null;
        foreach (var ep in _mux.GetEndPoints())
        {
            var s = _mux.GetServer(ep);
            var role = await GetRoleAsync(s);
            if (role == "slave") { targetReplica = s; break; }
        }
        Assert.NotNull(targetReplica);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await targetReplica!.ExecuteAsync("CLUSTER", "FAILOVER");

        // 等該節點變成 master
        var promoted = false;
        for (int i = 0; i < 60; i++)
        {
            await Task.Delay(500);
            var role = await GetRoleAsync(targetReplica);
            if (role == "master") { promoted = true; break; }
        }
        sw.Stop();

        Assert.True(promoted, "CLUSTER FAILOVER 後目標 replica 應升為 master");
        Assert.True(sw.ElapsedMilliseconds < 30_000,
            $"Graceful failover RTO={sw.ElapsedMilliseconds}ms 應 < 30s");

        // 仍有 3 個 master
        var masters = 0;
        foreach (var ep in _mux.GetEndPoints())
        {
            if (await GetRoleAsync(_mux.GetServer(ep)) == "master") masters++;
        }
        Assert.Equal(3, masters);
    }

    private static async Task<string> GetRoleAsync(IServer s)
    {
        var raw = (string?)await s.ExecuteAsync("INFO", "replication");
        if (string.IsNullOrEmpty(raw)) return "?";
        var line = raw.Split('\n').FirstOrDefault(l => l.StartsWith("role:"));
        return line?.Replace("role:", "").Trim() ?? "?";
    }
}
