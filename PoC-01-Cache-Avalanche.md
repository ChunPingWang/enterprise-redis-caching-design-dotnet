# PoC-01｜緩存雪崩（Cache Avalanche）

> **對應影片：** 「初学者才用随机过期时间，解决缓存雪崩问题！」  
> **核心論點：** 隨機過期時間（Random TTL Jitter）是初學者解法，僅能分散失效時間，  
> 無法解決「預熱腳本批次寫入導致 TTL 齊一」與「Redis 宕機全量失效」兩大根本問題。  
> **工程級正解：** 多層緩存（L1 Local + L2 Redis）＋ 非同步預熱 ＋ 邏輯過期標記 ＋ 熔斷降級

---

## 一、問題定義

| 項目 | 說明 |
|------|------|
| **現象** | 大量 Redis Key 在同一時間失效，請求全部打穿至 DB，造成 DB 瞬間過載甚至宕機 |
| **根本原因 A** | 批次預熱腳本以相同時間寫入大量 Key，TTL 完全一致 |
| **根本原因 B** | Redis 節點宕機，全量快取失效 |
| **初學者誤區** | 加上隨機 TTL（±N 分鐘）認為可解決，實際上批次宕機場景完全無效 |

---

## 二、解法對比

```
┌──────────────────────────────────────────────────────────────┐
│           初學者解法（Random TTL Jitter）                      │
│  TTL = 基礎時間 + random(1~5 分鐘)                            │
│  缺陷：Redis 宕機時，所有 Key 同時消失，隨機偏移毫無幫助          │
└──────────────────────────────────────────────────────────────┘

┌──────────────────────────────────────────────────────────────┐
│           工程級正解                                           │
│  1. 多層緩存：L1（JVM Heap / Caffeine）+ L2（Redis Cluster）  │
│  2. 邏輯過期：Value 內嵌 expireAt 欄位，Key 物理永不過期        │
│  3. 非同步預熱：背景 Worker 在邏輯過期前主動刷新                │
│  4. 熔斷降級：DB 壓力超閾值時返回預設值，不再穿透               │
└──────────────────────────────────────────────────────────────┘
```

---

## 三、產業場景設計

### 🏦 銀行業

**業務場景：** 每日凌晨批次結算後，利率表、匯率表、信用評分結果等同時寫入 Redis，TTL 統一設為隔日 09:00，造成開市瞬間全量失效。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 1-B-1 | 模擬凌晨批次結算寫入 1 萬筆匯率 Key，TTL 全數相同 |
| 1-B-2 | 壓測開市時段（08:59~09:01）的 QPS，確認 DB 壓力尖峰 |
| 1-B-3 | 實作 L1 本地緩存（Caffeine TTL = 30s）攔截熱點查詢 |
| 1-B-4 | 實作邏輯過期：`{"rate": 7.25, "expireAt": "2026-04-26T09:00:00"}` |
| 1-B-5 | 設計非同步預熱 Job：在 expireAt - 5min 觸發 DB 回填 |
| 1-B-6 | 熔斷策略：DB RT > 500ms 時返回前一版匯率，並觸發告警 |

**驗收指標：**
- 開市壓測期間 DB QPS 峰值降低 ≥ 80%
- 用戶端 P99 Latency < 50ms

---

### 🏭 製造業

**業務場景：** MES 系統在排班切換時（每班 08:00 / 16:00 / 00:00），大量生產工單、BOM 表、設備狀態快取同時失效，導致 ERP DB 瞬間過載，生產指令延遲下發。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 1-M-1 | 模擬三班制切換場景，5000 筆工單快取同時失效 |
| 1-M-2 | 壓測班次切換後 60 秒內的 DB 連線池耗盡情形 |
| 1-M-3 | 實作設備維度的 L1 本地快取，TTL = 10s（設備狀態變化快） |
| 1-M-4 | BOM 表使用邏輯過期，物理 Key 永不失效，每班次開始前 10 分鐘非同步預熱 |
| 1-M-5 | 設計工單快取分批刷新策略：依產線 ID hash 分 10 批，每批間隔 30s |
| 1-M-6 | 熔斷：ERP DB 超載時返回上一班次最後一版工單資料，並通知排程人員 |

**驗收指標：**
- 班次切換期間 ERP DB CPU < 60%
- 工單下發延遲 < 3s（原始 > 30s）

---

### 🛒 零售業

**業務場景：** 電商大促（雙11 / 618）前，商品運營批次上架 10 萬筆商品，預熱腳本統一設置 TTL = 24h，造成翌日同一時刻全量失效，促銷頁面無法訪問。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 1-R-1 | 模擬 10 萬筆商品同時寫入 Redis，TTL 統一 24h |
| 1-R-2 | 壓測 24h 後的失效瞬間，記錄 DB 錯誤率與用戶端 5xx 率 |
| 1-R-3 | 改造預熱腳本：依商品類目 hash 分散 TTL（20h~28h 均勻分布） |
| 1-R-4 | 首頁 Banner / 熱門商品使用邏輯過期策略，永不物理失效 |
| 1-R-5 | 非同步預熱 Worker 監聽 expireAt，提前 30 分鐘刷新熱門商品 |
| 1-R-6 | 熔斷 + 服務降級：DB 壓力超標時返回靜態化快照頁面（CDN 兜底） |

**驗收指標：**
- 大促期間緩存命中率 ≥ 99%
- DB QPS 不超過容量上限的 40%

---

## 四、技術實作規格

```java
// 邏輯過期 Value 結構
public class CacheWrapper<T> {
    private T data;
    private LocalDateTime expireAt;  // 邏輯過期時間
    // 物理 Key TTL = 永不過期 or 極長（如 30 天）
}

// 讀取流程
public T get(String key) {
    // 1. 先查 L1（Caffeine）
    T local = caffeineCache.getIfPresent(key);
    if (local != null) return local;

    // 2. 查 L2（Redis），含邏輯過期判斷
    CacheWrapper<T> wrapper = redis.get(key);
    if (wrapper == null) return fallback(key);  // 熔斷兜底

    if (wrapper.getExpireAt().isAfter(now())) {
        return wrapper.getData();  // 未邏輯過期，直接返回
    }

    // 3. 邏輯已過期，非同步刷新，同時返回舊資料（不阻塞）
    asyncRefresh(key);
    return wrapper.getData();  // 返回 stale data
}
```

---

## 五、壓測與指標設計

| 指標 | 工具 | 觀察點 |
|------|------|--------|
| DB QPS 峰值 | Prometheus + Grafana | 失效瞬間 DB 請求數 |
| 緩存命中率 | Redis INFO stats | keyspace_hits / keyspace_misses |
| P99 Latency | k6 / Gatling | 用戶端回應時間分布 |
| L1 命中率 | Caffeine metrics | localHitCount / totalLoadCount |
| 錯誤率 | Application APM | 5xx / timeout 比率 |

---

## 六、實驗環境

```yaml
# docker-compose.yml（基礎）
services:
  redis-cluster:
    image: redis:7.2
    # 3主3從配置
  mysql:
    image: mysql:8.0
    # 模擬 ERP / 商品 DB
  app:
    # Spring Boot 應用，含 Caffeine + Redisson
  prometheus:
    image: prom/prometheus
  grafana:
    image: grafana/grafana
```

---

## 七、交付物

- [ ] 壓測腳本（k6）：模擬各產業的流量尖峰
- [ ] 對比報告：隨機 TTL vs 邏輯過期 + 非同步預熱 的 DB 壓力對比圖
- [ ] Grafana Dashboard：緩存命中率、DB QPS、L1/L2 分層命中率
- [ ] Checklist：預熱腳本的 TTL 設計審查規範
