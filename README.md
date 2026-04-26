# 從測試學工程級 Redis 緩存設計（.NET 10 版）

> 本專案以 **測試先行（TDD）** 的方式，把 7 個常見的 Redis 緩存問題從「初學者解法」一路驗證到「工程級正解」。
> 每個結論都有對應的可重現測試 — 跑一遍 `dotnet test`，你會親眼看到「為什麼」需要這些設計。

---

## 一、為什麼用測試學？

讀「分散式鎖會阻塞」是一回事，**親眼看到 100 個並發請求 P99 延遲 ≥ 200ms** 是另一回事。

| 學習方式 | 你會記得 |
|---|---|
| 看文件 | 「分散式鎖不好」 |
| 看程式 | 「SETNX + 自旋等待」 |
| **跑測試** | 「P99=210ms vs 邏輯過期 P99=23ms — 我看到差距了」 |

每個 PoC 都包含至少一組「反例測試」，用來證明初學者解法在真實壓力下會失敗。

---

## 二、技術棧

| 層級 | 技術 |
|---|---|
| Runtime | **.NET 10.0.203** (`net10.0`) |
| Redis 客戶端 | StackExchange.Redis 2.8.31 |
| L1 本地快取 | `Microsoft.Extensions.Caching.Memory` (對應 Java Caffeine) |
| 測試框架 | xUnit 2.9 + `IAsyncLifetime` |
| Redis Server | redis:7.4-alpine（單節點 + 6 節點 Cluster） |
| 容器 | Docker Compose（host network mode） |

---

## 三、快速開始

### 1. 啟動 Redis

```bash
# 單節點（PoC-01/02/03/05/06/07 使用）
docker run -d --name poc-redis -p 6379:6379 redis:7.4-alpine \
  redis-server --maxmemory 512mb --maxmemory-policy noeviction

# 6 節點 Cluster（PoC-04 使用，3 Master + 3 Replica）
cd docker/cluster && docker compose up -d
docker exec poc-redis-cluster-1 redis-cli --cluster create \
  127.0.0.1:7001 127.0.0.1:7002 127.0.0.1:7003 \
  127.0.0.1:7004 127.0.0.1:7005 127.0.0.1:7006 \
  --cluster-replicas 1 --cluster-yes
```

### 2. 跑全部測試

```bash
dotnet test
# → 36 個測試全綠，4 秒完成
```

### 3. 跑單一 PoC

```bash
dotnet test --filter "FullyQualifiedName~Poc01"   # 緩存雪崩
dotnet test --filter "FullyQualifiedName~Poc05"   # 庫存扣減
```

---

## 四、PoC 一覽（從測試結果學設計）

| # | 主題 | 反例（初學者）測試 | 正例（工程級）測試 | 通過數 |
|---|---|---|---|---|
| 01 | 緩存雪崩 | 隨機 TTL 對 FLUSHDB 完全無效 | 邏輯過期 + rebuild lock：1000 並發 DB 只被打 1 次 | 4/4 |
| 02 | 緩存穿透 | 快取空值對隨機 Key 攻擊 → 1000 全穿透 | Bloom Filter 攔截後 < 50/1000 穿透 | 9/9 |
| 03 | 緩存擊穿 | 分散式鎖 P99 ≥ 150ms（受阻塞） | 邏輯過期 P99 < 100ms（無阻塞），DB 同樣 hits=1 | 2/2 |
| 04 | Redis Cluster | 跨 slot MGET 直接被拒絕 | Hash Tag 同 slot；FAILOVER < 30s 收斂 | 5/5 |
| 05 | 庫存扣減 | GET-then-DECR 高並發超賣（負數庫存） | Lua 原子扣減 1000 並發精確 = 100 件 | 5/5 |
| 06 | 記憶體管理 | TTL 過期不立即釋放（不訪問則殘留） | `noeviction` 觸發 OOM；`allkeys-lru` 自動淘汰 | 5/5 |
| 07 | 五大深坑 | DEL 阻塞、Pipeline 非事務、單節點 WAIT 立即返 0 | UNLINK 非阻塞；分批 Pipeline 10000 SET < 5s | 6/6 |

**總計：36/36 通過**

---

## 五、基礎原理速習

### 5.1 緩存命中模式

```
請求 ──► [L1 in-process] ──hit──► return        ← 微秒級，不打 Redis
            │ miss
            ▼
       [L2 Redis] ────────hit──► fill L1 ─► return ← 毫秒級
            │ miss
            ▼
       [Loader: DB] ─────────► fill L2 + L1 ─► return ← 數十毫秒
```

**設計原則**：層層攔截，越外層越快、越便宜。但**冷啟動瞬間並發**仍會擊穿到 DB — 這就是 PoC-03 的主題。

### 5.2 「邏輯過期」的精髓

```csharp
public sealed record LogicalCacheEntry<T>(T Data, DateTimeOffset ExpireAt)
{
    public bool IsLogicallyExpired(DateTimeOffset now) => now >= ExpireAt;
}
```

物理 Key（Redis）**永不過期**；過期時間放在 Value 內由應用層判斷。
讀取流程：

1. Redis hit + 邏輯未過期 → 直接返回 ✅
2. Redis hit + 邏輯已過期 → **立即返回舊值** + 嘗試搶 rebuild lock 觸發背景重建
3. 背景任務查 DB、寫回 Redis、刪 lock

**關鍵：所有請求立即返回，無人阻塞。** DB 在「失效瞬間」最多被打 1 次（搶到 lock 的那位）。

### 5.3 Bloom Filter 三句話

- **加入**：把 Key 透過 K 個 hash 函數映射到 bitmap 的 K 個位置，全部置 1。
- **查詢**：檢查那 K 個位置都是 1 → 「可能存在」；任一為 0 → **必定不存在**。
- **特性**：No False Negative（已加入的必定命中），誤判率（False Positive）可由 m, k 公式精確控制。

### 5.4 Lua Script 為什麼能防超賣

Redis 是**單執行緒**處理命令。Lua Script 在 Server 端**原子執行**整段邏輯（GET → 比較 → DECRBY），中間不可能被其他 client 插隊。客戶端用 GET-then-DECR 兩次 RTT 之間，其他 client 可以見縫插針 — 這就是超賣的根本原因。

### 5.5 Redis Cluster 的 Hash Slot 與 Hash Tag

- 共 16384 個 slot，Key 透過 `CRC16 % 16384` 映射到 slot。
- 跨 slot 的 MGET / MULTI 會被**直接拒絕**。
- 想讓多個 Key 落在同一 slot：用 **Hash Tag** — `{order:42}:item:1`、`{order:42}:item:2` 中間的 `{...}` 內容才參與 hash 計算。

---

## 六、初學者誤區一條條打臉

### 誤區 1：「我加隨機 TTL 就能解決緩存雪崩」

**測試 `Poc01_AvalancheTests.RandomTtl_DoesNotProtect_AgainstFlushdb` 證明：**

```csharp
// 100 個 key，每個 TTL = 600~900s 隨機
for (int i = 0; i < 100; i++)
    await db.StringSetAsync($"rate:{i}", $"v{i}",
        TimeSpan.FromSeconds(600 + rng.Next(0, 300)));

// Redis 整體失效（FLUSHDB = 模擬節點宕機重啟、無持久化）
await db.ExecuteAsync("FLUSHDB");

// 結果：100 個全消失，隨機 TTL 完全不起作用
Assert.Equal(0, existsAfter);
```

**結論**：隨機 TTL 只能分散「正常 TTL 到期」的時間點，**對 Redis 整體失效（宕機/重啟/錯誤運維）完全無效**。真正的解法是 **多層緩存（L1 兜底）+ 邏輯過期（不依賴物理 TTL）**。

### 誤區 2：「我快取空值就能擋住穿透」

**測試 `Poc02_PenetrationTests.CacheNullValue_FailsAgainst_RandomKeyAttack` 證明：**

```csharp
// 攻擊者每次用「不同的隨機 SKU」
for (int i = 0; i < 1000; i++)
    await Lookup($"attack-{Guid.NewGuid():N}");

Assert.Equal(1000, dbHits); // 1000 次全部穿透 DB
```

每個請求都是「沒見過的 Key」，快取空值表毫無命中。**Bloom Filter** 才是正解 — 對「不可能存在」的 Key 直接 O(1) 攔截。

### 誤區 3：「我加分散式鎖就能擋住擊穿」

**測試 `Poc03_BreakdownTests.DistributedLock_ProtectsDb_ButBlocksRequests` 證明：**

```csharp
// 100 並發 + 200ms DB 查詢 + 分散式鎖
var p99 = latencies[(int)(n * 0.99) - 1];
Assert.True(p99 >= 150, $"分散式鎖 P99={p99}ms 應 ≥ ~200ms (受阻塞)");
```

DB 確實只被打 1 次，但**剩下 99 個請求全在等鎖**，P99 ≥ DB 查詢時間。對比邏輯過期方案 P99 < 100ms — DB 也是 1 次。

### 誤區 4：「我 GET 後 DECR 就能扣庫存」

**測試 `Poc05_InventoryTests.NaiveGetThenDecr_OversellsUnderConcurrency` 證明：**

1000 並發、庫存 100、每人扣 1 件 → **超賣**（成功 > 100 或剩餘 < 0）。

GET 與 DECR 之間有 RTT 縫隙，多個 client 都看到 `cur > 0` 後競相 DECR。Lua Script 才是唯一可靠解法。

### 誤區 5：「TTL 到期記憶體就會釋放」

**測試 `Poc06_MemoryTests.TtlExpired_DoesNotImmediately_FreeMemory_WithoutAccess` 證明：**

寫入 1000 個 1 秒 TTL 的 Key，等 2 秒後 **不訪問**這些 Key，DBSIZE 仍然殘留若干。Redis 採用：

- **惰性刪除**：訪問時才檢查並刪除
- **定期刪除**：每 100ms 掃 ~20 個過期 Key（無法清完海量）

生產環境必須搭配 `maxmemory` + 淘汰策略避免 OOM。

---

## 七、從測試學設計：每個 PoC 的學習點

### PoC-01：緩存雪崩（4 通過）

| 測試 | 學到 |
|---|---|
| `RandomTtl_DoesNotProtect_AgainstFlushdb` | 隨機 TTL 是表面解法 |
| `LogicalExpiry_AsyncRebuild_DbHitOnce_UnderHighConcurrency` | rebuild lock + stale 返回，DB hit=1 |
| `L1_Hit_Avoids_Redis_Roundtrip` | L1 命中比 Redis 快兩個數量級 |
| `L1_Reduces_Loader_Calls_Under_Concurrency` | L1 對穩態壓力極有效；對「冷啟動並發」無能為力（驚群） |

**核心 API：**

```csharp
public async Task<string?> GetAsync(string key, Func<Task<string?>> loader, TimeSpan l2Ttl)
{
    if (_l1.TryGetValue<string>(key, out var v1) && v1 is not null) {
        Interlocked.Increment(ref L1Hits);
        return v1;
    }
    var raw = await _l2.StringGetAsync(key);
    if (raw.HasValue) {
        Interlocked.Increment(ref L2Hits);
        _l1.Set(key, (string)raw!, _l1Ttl);
        return raw;
    }
    Interlocked.Increment(ref LoaderHits);
    var fresh = await loader();
    if (fresh is not null) {
        await _l2.StringSetAsync(key, fresh, l2Ttl);
        _l1.Set(key, fresh, _l1Ttl);
    }
    return fresh;
}
```

### PoC-02：緩存穿透（9 通過）

| 測試 | 學到 |
|---|---|
| `CacheNullValue_FailsAgainst_RandomKeyAttack` | 1000 隨機攻擊 → 1000 穿透 |
| `BloomFilter_Blocks_AllNonExistentKeys` | 攔截後 < 50/1000 穿透 |
| `BloomFilter_NoFalseNegative_OnExistingKeys` | 10000 已加入元素全部命中（核心特性） |
| `BloomFilter_FalsePositiveRate_WithinBound` | 實測 FP 率符合 `m = -n·ln(p)/(ln 2)²` |
| `GatewayLevel_FormatCheck` (Theory ×5) | 正則前置攔截不合法 ID |

**自製 Bloom Filter（教學用）：**

```csharp
var bloom = new BloomFilter(expectedItems: 5_000_000, falsePositiveRate: 0.005);
foreach (var sku in legitSkus) bloom.Add(sku);

if (!bloom.MightContain(probeSku)) return null; // 一定不存在
```

> 生產環境用 `RedisBloom` 模組的 `BF.ADD / BF.EXISTS` 跨 process 共享。

### PoC-03：緩存擊穿（2 通過）

對比 100 並發、200ms DB 查詢下兩種策略：

| 策略 | DB hits | P99 latency | 用戶體驗 |
|---|---|---|---|
| 分散式鎖 | 1 | ≥ 150ms（≈ DB 時間） | 99% 阻塞等待 |
| 邏輯過期 | 1 | < 100ms | 立即返回舊值，背景重建 |

```csharp
// 工程級正解
public static async Task<string?> WithLogicalExpiry(IDatabase db, string key,
    Func<Task<string>> loader, TimeSpan logicalTtl)
{
    var raw = await db.StringGetAsync(key);
    var entry = LogicalCacheEntry<string>.FromJson(raw);
    if (entry is null) return null;
    if (!entry.IsLogicallyExpired(DateTimeOffset.UtcNow))
        return entry.Data;

    var got = await db.StringSetAsync("rebuild:" + key, "1",
        TimeSpan.FromSeconds(30), When.NotExists);
    if (got) {
        _ = Task.Run(async () => {
            try {
                var fresh = await loader();
                var ne = new LogicalCacheEntry<string>(fresh,
                    DateTimeOffset.UtcNow.Add(logicalTtl));
                await db.StringSetAsync(key, ne.ToJson());
            }
            finally { await db.KeyDeleteAsync("rebuild:" + key); }
        });
    }
    return entry.Data; // stale-while-revalidate
}
```

### PoC-04：Redis Cluster（5 通過）

| 測試 | 學到 |
|---|---|
| `Cluster_HasThreeMasters` | 客戶端能正確識別拓撲 |
| `Cluster_AllSlotsCovered_WriteAndRead` | 16384 slots 全覆蓋，任意 Key 可寫讀 |
| `HashTag_ColocatesKeys_IntoSameSlot` | `{order:42}:item:N` 同 slot，可 MGET |
| `CrossSlot_MultiKeyOp_IsRejected` | 跨 slot 多 key 操作被 client/server 拒絕 |
| `ClusterFailover_ReplicaPromoted_ToMaster` | Graceful failover < 30s 收斂 |

**踩過的坑：** SE.Redis 的 `IServer.IsReplica` 是連線時快取，failover 後不會更新 → 改查 `INFO replication` 的 `role:` 欄位。

### PoC-05：庫存扣減（5 通過）

```lua
-- inventory_deduct.lua
local current = tonumber(redis.call('GET', KEYS[1]))
if current == nil then return -2 end
if current < tonumber(ARGV[1]) then return -1 end
return redis.call('DECRBY', KEYS[1], ARGV[1])
```

| 測試 | 學到 |
|---|---|
| `NaiveGetThenDecr_OversellsUnderConcurrency` | 看到負數庫存才會記得 |
| `LuaAtomicDeduct_NoOversell_UnderHighConcurrency` | 1000 並發精確 100 成功，900 庫存不足 |
| `IdempotentDeduct_SameRequestId_DeductsOnce` | 冪等 Key 防重 5 次重試只扣 1 次 |
| `OutboxPattern_RecordsAll_SuccessfulDeductions` | 扣減 + outbox push 同一 Lua 原子 |

### PoC-06：記憶體管理（5 通過）

| 測試 | 學到 |
|---|---|
| `TtlExpired_DoesNotImmediately_FreeMemory_WithoutAccess` | 不訪問就不釋放 |
| `LazyExpiration_OnAccess_ReturnsNil` | 訪問才觸發惰性刪除 |
| `Noeviction_RejectsWrites_When_MaxmemoryReached` | OOM 拒絕寫入（銀行用） |
| `AllkeysLru_EvictsKeys_WhenMemoryReached` | 自動淘汰最久未用（一般快取） |
| `Unlink_Vs_Del_BothRemoveBigKey` | UNLINK 非阻塞回收 |

**淘汰策略選擇矩陣：**

| 業務 | 策略 | 理由 |
|---|---|---|
| 銀行核心 | `noeviction` | 寧可拒絕寫入也不丟資料 |
| 製造業設備狀態 | `volatile-lru` | 只淘汰有 TTL 的 |
| 零售商品快取 | `allkeys-lfu` | 保留高頻熱點 |

### PoC-07：五大深坑（6 通過）

| 坑 | 測試 | 學到 |
|---|---|---|
| Big Key | `BigKey_HashWithManyFields_UseUnlink` | UNLINK 對 50000 fields Hash 毫秒級返回 |
| Hot Key | `HotKey_L1Cache_ReducesRedisQps` | L1 攔截 99%+，Redis 真正 QPS 降為個位數 |
| 持久化 | `Persistence_BgSave_IsAsync_DoesNotBlock` | BGSAVE 立即返回，期間仍可讀寫 |
| 主從不一致 | `ReadAfterWrite_Wait_NumReplicas_BehaviorOnSingleNode` | WAIT 命令的語意 |
| Pipeline | `Pipeline_BatchedExecution_ShouldSucceed` | 10000 SET 分批 < 5s |
| Pipeline | `Pipeline_IsNotTransaction_PartialFailureAllowed` | Pipeline ≠ MULTI/EXEC，部分失敗不回滾 |

---

## 八、目錄結構

```
.
├── src/
│   └── CachingCore/
│       ├── BloomFilter.cs                  # 教學用 in-memory Bloom Filter
│       ├── CacheBreakdownStrategies.cs     # 分散式鎖 vs 邏輯過期
│       ├── InventoryScripts.cs             # Lua 原子扣減 / 冪等扣減
│       ├── LogicalCacheEntry.cs            # 邏輯過期 Value Wrapper
│       ├── MultiLevelCache.cs              # L1 (MemoryCache) + L2 (Redis)
│       └── RedisConnectionProvider.cs
├── tests/
│   └── CachingCore.Tests/
│       ├── RedisFixture.cs                 # xUnit Collection Fixture
│       ├── Poc01_AvalancheTests.cs         # 緩存雪崩
│       ├── Poc01_MultiLevelTests.cs        # 多層緩存
│       ├── Poc02_PenetrationTests.cs       # 緩存穿透
│       ├── Poc03_BreakdownTests.cs         # 緩存擊穿
│       ├── Poc04_ClusterTests.cs           # Redis Cluster
│       ├── Poc05_InventoryTests.cs         # 庫存扣減
│       ├── Poc06_MemoryTests.cs            # 記憶體管理
│       └── Poc07_PitfallsTests.cs          # 五大深坑
├── docker/
│   └── cluster/
│       └── docker-compose.yml              # 6 節點 Cluster (host network)
├── PoC-01-Cache-Avalanche.md ~ PoC-07-Production-Pitfalls.md  # 各 PoC 設計文件
└── RedisCachingPoc.slnx
```

---

## 九、後續延伸題目

1. 把 `BloomFilter` 換成 RedisBloom 模組（`BF.ADD / BF.EXISTS / BF.RESERVE`），讓多個 process 共享同一個 Bloom。
2. `MultiLevelCache` 加入 single-flight（`SemaphoreSlim` 或 `Lazy<Task<T>>`）來解決冷啟動驚群。
3. `WithLogicalExpiry` 加入 stale data 監控：`stale 停留時間 > N 秒`告警（PoC-03 的 3-M-5 工項）。
4. 用 `BenchmarkDotNet` 量化 Pipeline 不同 batchSize 的吞吐曲線（PoC-07 工項 7-5-1）。
5. 把 `InventoryScripts` 整合 Transactional Outbox + 真實 PostgreSQL，做端到端對帳（PoC-05 工項 5-B-4 ~ 5-B-6）。

---

## 十、為什麼這個專案值得重做一遍

很多人寫過「Redis 快取教學」— 但**先讓你看到舊解法失敗**的不多。
這個專案的核心信念是：**工程設計的每個決策都應該有可重現的測試證明**。當你能寫出一個讓初學者解法穩定失敗的測試，你才真正理解了那個設計為什麼必要。

```bash
git clone https://github.com/ChunPingWang/enterprise-redis-caching-design-dotnet.git
cd enterprise-redis-caching-design-dotnet
docker run -d --name poc-redis -p 6379:6379 redis:7.4-alpine
dotnet test
```

**36/36 通過。看著數字，理解設計。**
