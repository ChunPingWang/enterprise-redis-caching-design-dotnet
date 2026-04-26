# PoC-07｜生產環境 Redis 五大深坑避坑指南

> **對應影片：** 「Redis五大地狱级深坑！」  
> **核心論點：** Redis 生產事故多源於對底層機制的錯誤假設。  
> 五大深坑涵蓋：Big Key 阻塞、Hot Key 熱點、持久化誤配置、主從不一致、以及 Pipeline 誤用。  
> 每個坑均有可重現的最小實驗，並附各產業對應的風險場景與防護措施。

---

## 一、五大深坑總覽

| 深坑 | 問題描述 | 危害等級 |
|------|---------|---------|
| **坑 1：Big Key** | 單個 Key 的 Value 過大（> 1MB），DEL / 序列化阻塞主執行緒 | ⚠️ 嚴重 |
| **坑 2：Hot Key** | 單個 Key QPS 過高（> 10 萬/s），超出單 Redis 節點處理能力 | ⚠️ 嚴重 |
| **坑 3：持久化誤配** | AOF / RDB 設定錯誤，重啟後資料遺失或 Fork 阻塞主執行緒 | 🔴 致命 |
| **坑 4：主從不一致** | 從節點讀到舊資料 / 主節點寫入後從節點延遲同步 | ⚠️ 嚴重 |
| **坑 5：Pipeline 誤用** | Pipeline 批次命令過多，回應超時 / 記憶體堆積 | ⚠️ 嚴重 |

---

## 二、坑 1：Big Key（大 Key 阻塞）

### 問題原理

```
Redis 單執行緒：所有命令依序執行
Big Key 操作（DEL, HGETALL, SMEMBERS, LRANGE 全量讀）耗時長
→ 其他命令阻塞等待 → 整個 Redis 停頓數秒
```

### 各產業場景

| 產業 | Big Key 成因 | 風險 |
|------|------------|------|
| 🏦 銀行 | 客戶交易歷史存為單一 JSON（1 個客戶 10 年流水 > 5MB） | 報表查詢時 Redis 停頓，影響所有交易 |
| 🏭 製造 | BOM 表全量序列化存為 Hash（1 個 BOM > 2000 個料號）| 讀取 BOM 時阻塞 MES 指令下發 |
| 🛒 零售 | 購物車使用 List 存所有商品（用戶收藏 1000 件商品） | 讀取購物車時 Redis 停頓 |

### 實驗設計

| 工項 | 說明 |
|------|------|
| 7-1-1 | 寫入 5MB 的 String Key，執行 DEL，用 `redis-cli --latency` 觀察阻塞時間 |
| 7-1-2 | 對比 `DEL`（同步）vs `UNLINK`（非同步，Redis 4.0+）的主執行緒阻塞時間 |
| 7-1-3 | 使用 `redis-cli --bigkeys` 掃描各產業 Redis，列出 Top 10 大 Key |
| 7-1-4 | 重構方案：Hash 分片（`product:detail:12345:base` / `product:detail:12345:images`）|

### 防護措施

```bash
# 非同步刪除（Redis 4.0+）
redis-cli UNLINK bigkey  # 非阻塞，背景執行緒回收記憶體

# 大 Hash 拆分讀取（避免 HGETALL）
redis-cli HSCAN bigkey 0 COUNT 100  # 分批掃描

# 設定單 Key 大小告警（業務層）
# 寫入前檢查 Value 大小：if len(value) > 1MB then alert
```

---

## 三、坑 2：Hot Key（熱點 Key）

### 問題原理

```
Redis Cluster 中，單一 Key 固定在某一節點
若某 Key QPS > 10 萬/s，該節點 CPU 100% → 整個 Slot 無法服務
其他節點閒置，無法分擔該 Key 的壓力
```

### 各產業場景

| 產業 | Hot Key 成因 | 風險 |
|------|------------|------|
| 🏦 銀行 | 黃金即時報價 Key，全行 100 萬用戶同時刷新 | 報價節點 CPU 滿，返回逾時 |
| 🏭 製造 | 最熱門物料的庫存 Key，所有產線高頻查詢 | WMS 查詢全面超時 |
| 🛒 零售 | 秒殺商品庫存 Key，10 萬 QPS 集中單節點 | 購物流程全面 500 |

### 實驗設計

| 工項 | 說明 |
|------|------|
| 7-2-1 | 建立 Cluster，對單一 Key 打 10 萬 QPS，觀察對應節點 CPU 曲線 |
| 7-2-2 | 實作本地快取（Caffeine）前置攔截：L1 命中後不查 Redis，熱 Key QPS 下降 99% |
| 7-2-3 | 實作 Key 分片（Replica Read）：`hotkey:0` ~ `hotkey:9` 隨機選一個讀，寫時全部更新 |
| 7-2-4 | 使用 `redis-cli --hotkeys`（Redis 4.0+，需 LFU 策略）識別熱 Key |

### 防護措施

```java
// 方案 A：本地快取前置（最佳）
String value = localCache.get(key);  // Caffeine L1
if (value == null) {
    value = redis.get(key);          // L2 Redis
    localCache.put(key, value, 5, TimeUnit.SECONDS);
}

// 方案 B：Key 分片讀取（適合讀多寫少）
int shard = ThreadLocalRandom.current().nextInt(10);
String shardKey = key + ":" + shard;
String value = redis.get(shardKey);

// 寫入時同步所有分片
for (int i = 0; i < 10; i++) {
    redis.set(key + ":" + i, newValue);
}
```

---

## 四、坑 3：持久化誤配置

### 問題原理

```
RDB：Fork 子程序進行全量快照
  → 大記憶體時 Fork 本身耗時數秒，Copy-On-Write 期間記憶體翻倍
  → 主執行緒短暫停頓（Latency Spike）

AOF：每次寫入追加日誌
  → fsync = always：效能最差但最安全
  → fsync = everysec：每秒 fsync，可能丟失 1s 資料
  → fsync = no：OS 決定 fsync 時機，可能丟失大量資料（default）
```

### 各產業場景

| 產業 | 誤配置場景 | 後果 |
|------|----------|------|
| 🏦 銀行 | AOF fsync = no，Redis 宕機損失分鐘級資料 | 交易狀態不一致，監管罰款 |
| 🏭 製造 | RDB save 60 1（每分鐘快照），大記憶體 Fork 阻塞生產指令 | 產線暫停 |
| 🛒 零售 | 關閉持久化（追求效能），重啟後快取全失效觸發雪崩 | 大促期間全站宕機 |

### 實驗設計

| 工項 | 說明 |
|------|------|
| 7-3-1 | 8GB 記憶體 Redis 執行 BGSAVE，用 `redis-cli --latency` 量測 Fork 阻塞時間 |
| 7-3-2 | 對比 AOF fsync = always / everysec / no 三種配置的 TPS 差異 |
| 7-3-3 | 模擬 Redis 強制 kill，各配置下的資料遺失量對比 |
| 7-3-4 | 實作 AOF Rewrite 觸發時機優化（避免業務高峰期觸發） |

### 各產業建議配置

```conf
# 銀行業（強一致，容忍效能損耗）
appendonly yes
appendfsync always          # 每次寫入 fsync，RPO = 0
no-appendfsync-on-rewrite yes  # Rewrite 期間不 fsync，避免阻塞

# 製造業（平衡）
appendonly yes
appendfsync everysec        # 最多丟失 1 秒
save ""                     # 關閉 RDB（避免 Fork 阻塞）
aof-rewrite-incremental-fsync yes

# 零售業（高效能，可接受少量資料遺失）
appendonly yes
appendfsync everysec
save 300 10                 # 5 分鐘有 10 次寫入才做 RDB
```

---

## 五、坑 4：主從不一致（Read-After-Write 問題）

### 問題原理

```
寫入 Master → 非同步複製到 Replica → 存在複製延遲
業務讀取 Replica → 可能讀到舊資料
高延遲場景：Replica 同步延遲 > 100ms 時，讀到過期資料
```

### 各產業場景

| 產業 | 不一致場景 | 後果 |
|------|----------|------|
| 🏦 銀行 | 轉帳後立即查詢餘額打到 Replica，返回舊餘額 | 用戶誤判，客服投訴 |
| 🏭 製造 | 工單寫入 Master，MES 讀 Replica 拿到舊工單 | 生產執行舊版工單，品質問題 |
| 🛒 零售 | 庫存扣減寫 Master，讀 Replica 返回舊庫存，超賣 | 訂單超賣，退款風險 |

### 實驗設計

| 工項 | 說明 |
|------|------|
| 7-4-1 | 主從環境：寫入 Master 後立即讀 Replica，用 `WAIT` 命令量測複製延遲分布 |
| 7-4-2 | 網路限速模擬：主從間 100ms 延遲，觀察業務讀到舊資料的比率 |
| 7-4-3 | 實作 Read-After-Write 一致性：寫操作後強制讀 Master（`WAIT 1 0` 等待至少 1 個 Replica 確認） |
| 7-4-4 | 設計路由策略：強一致讀走 Master，最終一致讀走 Replica |

### 防護措施

```java
// 方案 A：WAIT 確保 Replica 同步（犧牲效能）
redis.set(key, value);
redis.wait(1, 100);  // 等待 1 個 Replica 同步，超時 100ms

// 方案 B：Write-Through 標記（輕量）
// 寫入後，在 ThreadLocal / Header 中標記「本次 Session 需讀 Master」
// 後續讀取若有此標記，強制走 Master

// 方案 C：業務層分流（推薦）
// 強一致場景（餘額查詢、庫存確認）→ 固定讀 Master
// 弱一致場景（商品詳情、推薦列表）→ 讀 Replica
```

---

## 六、坑 5：Pipeline 誤用

### 問題原理

```
Pipeline 將多個命令批次發送，減少 RTT
誤用場景：
  1. Pipeline 命令數過多（> 10000），Server 端緩衝區堆積，OOM
  2. Pipeline 中途有命令失敗，不回滾（非事務），部分執行
  3. Cluster 模式：Pipeline 命令必須在同一 Slot，否則報錯
```

### 各產業場景

| 產業 | 誤用場景 | 後果 |
|------|----------|------|
| 🏦 銀行 | 批次初始化 100 萬個 Key 使用單一 Pipeline，Server OOM | Redis 宕機 |
| 🏭 製造 | Cluster 模式 Pipeline 跨 Slot，MES 批次寫入失敗 | 工單資料部分丟失 |
| 🛒 零售 | 大促前預熱 10 萬商品，Pipeline 命令超過緩衝區上限 | 預熱失敗，大促直接雪崩 |

### 實驗設計

| 工項 | 說明 |
|------|------|
| 7-5-1 | Pipeline 每批 100 vs 1000 vs 10000 命令，對比 Server 記憶體和回應時間 |
| 7-5-2 | Cluster 模式：Pipeline 混入不同 Slot 的 Key，觀察錯誤率 |
| 7-5-3 | 正確實作：分批 Pipeline（每批 ≤ 500 命令），帶錯誤處理 |
| 7-5-4 | 對比 Pipeline vs Lua Script 在批次操作場景下的效能與一致性 |

### 正確使用 Pipeline

```java
// 正確：分批執行 Pipeline
int batchSize = 500;
List<String> keys = getAllKeys();  // 可能 10 萬個
for (int i = 0; i < keys.size(); i += batchSize) {
    List<String> batch = keys.subList(i, Math.min(i + batchSize, keys.size()));
    Pipeline pipeline = jedis.pipelined();
    for (String key : batch) {
        pipeline.set(key, generateValue(key));
    }
    List<Object> results = pipeline.syncAndReturnAll();
    // 處理每個結果，識別失敗的命令
    handleResults(batch, results);
}
```

---

## 七、生產環境 Redis Checklist

| 類別 | 檢查項 | 銀行 | 製造 | 零售 |
|------|--------|------|------|------|
| **Big Key** | 上線前 BigKey 掃描，無 Key > 1MB | ✅ | ✅ | ✅ |
| **Hot Key** | 識別高頻 Key，配置 L1 本地快取 | ✅ | ✅ | ✅ |
| **持久化** | AOF 啟用，fsync 策略符合業務 RPO 要求 | always | everysec | everysec |
| **主從一致** | 強一致讀走 Master 的路由策略設計 | ✅ | ✅ | 部分 |
| **Pipeline** | 批次操作分批（≤ 500/批），錯誤逐筆處理 | ✅ | ✅ | ✅ |
| **maxmemory** | 設定 maxmemory 上限，策略符合業務需求 | noeviction | volatile-lru | allkeys-lfu |
| **監控** | expired_keys / evicted_keys / 碎片率 告警配置 | ✅ | ✅ | ✅ |
| **UNLINK** | 確認 DEL 大 Key 時改用 UNLINK | ✅ | ✅ | ✅ |

---

## 八、交付物

- [ ] 各深坑最小可重現實驗腳本（Shell / Python）
- [ ] Big Key 掃描與重構建議報告（各產業）
- [ ] Hot Key 識別工具整合（Redis 4.0+ LFU + Prometheus）
- [ ] 各產業持久化配置基準文件（含合規說明）
- [ ] 主從一致性讀路由設計方案文件
- [ ] Pipeline 最佳實踐範例程式碼（Java / Python）
- [ ] 生產環境 Redis Checklist 文件（可直接用於上線審查）
