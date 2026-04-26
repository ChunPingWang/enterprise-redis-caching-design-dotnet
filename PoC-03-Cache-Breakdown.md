# PoC-03｜緩存擊穿（Cache Breakdown）

> **對應影片：** 「初学者才用分布式锁，解决缓存击穿问题！」  
> **核心論點：** 分散式鎖（Distributed Lock）是初學者解法，鎖競爭下所有等待執行緒  
> 阻塞，系統吞吐量崩潰；死鎖、鎖超時等問題在高併發下極難調校。  
> **工程級正解：** 邏輯過期（Logical Expiry）＋ 非同步執行緒重建快取 ＋ 返回舊資料（Stale-While-Revalidate）

---

## 一、問題定義

| 項目 | 說明 |
|------|------|
| **現象** | 某個熱點 Key 物理過期的瞬間，大量並發請求同時 Cache Miss，全部打穿 DB |
| **與雪崩的差異** | 雪崩 = 大量不同 Key 同時失效；擊穿 = 單一熱點 Key 失效 |
| **初學者誤區** | 加分散式鎖確保只有一個請求查 DB，但鎖等待期間其他請求全部阻塞，P99 Latency 暴漲；高併發下死鎖與鎖超時難以調校 |

---

## 二、解法對比

```
┌──────────────────────────────────────────────────────────────┐
│           初學者解法（Distributed Lock）                       │
│  Cache Miss → 搶分散式鎖 → 查 DB → 寫 Redis → 釋放鎖         │
│  未搶到鎖的執行緒：自旋等待 or sleep retry                    │
│                                                              │
│  缺陷：                                                       │
│  - 高併發下 999 個執行緒等待 1 個，吞吐量崩潰                  │
│  - 鎖持有者 crash → 死鎖（需 TTL 兜底，但 TTL 難設）           │
│  - 鎖競爭本身消耗大量 Redis 資源（SETNX 輪詢）                 │
└──────────────────────────────────────────────────────────────┘

┌──────────────────────────────────────────────────────────────┐
│           工程級正解（Logical Expiry）                         │
│  Redis Key 物理永不過期                                        │
│  Value 中內嵌 expireAt 欄位，由應用層判斷是否邏輯過期           │
│                                                              │
│  查詢流程：                                                    │
│  1. Redis 命中 → 判斷 expireAt                               │
│  2. 未過期 → 直接返回                                         │
│  3. 已過期 → 返回舊資料（Stale） + 非同步執行緒重建快取         │
│     若已有其他執行緒在重建（輕量互斥標記）→ 直接返回舊資料      │
│  ＊ 重點：所有請求皆立即返回，不阻塞                           │
└──────────────────────────────────────────────────────────────┘
```

---

## 三、邏輯過期流程圖

```
Request
  │
  ▼
Redis GET(key)
  │
  ├── NULL → 直接返回 null（熱 Key 應已預熱，正常不會到這）
  │
  └── CacheWrapper { data, expireAt }
        │
        ├── expireAt > now() → 直接返回 data ✅
        │
        └── expireAt ≤ now()（邏輯已過期）
              │
              ├── 嘗試 SET rebuild_lock:key NX EX 30
              │     │
              │     ├── 搶到鎖 → 開啟非同步執行緒重建快取 → 返回舊 data
              │     │
              │     └── 未搶到（已有執行緒在重建）→ 直接返回舊 data ✅
              │
              （所有路徑皆立即返回，無阻塞）
```

---

## 四、產業場景設計

### 🏦 銀行業

**業務場景：** 黃金現貨價格、即時匯率、基金淨值（NAV）等高頻查詢熱點 Key，到達 TTL 後，數萬用戶同時刷新導致熱 Key 擊穿，報價系統 DB 瞬間超載。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 3-B-1 | 模擬「黃金報價」熱 Key，設定 TTL = 60s，5000 併發壓測失效瞬間 |
| 3-B-2 | 實作分散式鎖方案，量測 P50/P99/P999 Latency 及 DB QPS 尖峰 |
| 3-B-3 | 改為邏輯過期方案，同等壓測條件下對比指標 |
| 3-B-4 | 設計報價資料邏輯過期時間 = 30s，非同步更新執行緒 Pool 大小 = 5 |
| 3-B-5 | 容忍性測試：非同步更新 DB 查詢耗時 3s 時，用戶端最多看到幾秒的舊報價？ |
| 3-B-6 | 合規設計：舊報價返回時需在 UI 標示「報價延遲，最終以成交為準」 |

**特別考量（銀行合規）：**
- 邏輯過期的「返回舊資料」模式需符合監管要求
- 對於外匯交易等即時性極高的場景，需評估是否允許 stale data（可能需搭配強制重整機制）

**驗收指標：**
- 熱 Key 失效後，P99 Latency < 100ms（分散式鎖方案通常 > 2s）
- DB QPS 尖峰 = 1（只有非同步執行緒查 DB，主請求全部返回舊資料）

---

### 🏭 製造業

**業務場景：** 某熱門物料的庫存餘量（Inventory Quantity）是 MES 和 WMS 最高頻的查詢 Key，物料計劃員、產線作業員、自動補料系統同時查詢。Key 過期瞬間打穿 WMS DB。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 3-M-1 | 模擬「物料 A 庫存餘量」單一熱 Key，1000 併發壓測過期瞬間 |
| 3-M-2 | 實作分散式鎖方案，記錄 WMS DB 連線數峰值 |
| 3-M-3 | 改為邏輯過期方案：庫存資料邏輯過期 = 10s，非同步更新 |
| 3-M-4 | 庫存扣減（Write）時同步更新 Redis Value 與 expireAt（保持資料新鮮） |
| 3-M-5 | 設計「庫存資料新鮮度」監控：stale data 停留時間 > 30s 告警 |
| 3-M-6 | 非同步更新失敗時（DB 異常）的降級：延長 expireAt，繼續返回舊數據 + 告警 |

**驗收指標：**
- WMS DB 連線數峰值不超過連線池容量的 20%
- 物料查詢 API P99 < 50ms（全程無阻塞）

---

### 🛒 零售業

**業務場景：** 秒殺活動期間，「爆款商品詳情頁」是單一熱 Key，TTL = 5 分鐘。活動開始時快取命中率高，但 TTL 到期後數萬用戶同時刷新，擊穿商品 DB。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 3-R-1 | 模擬「爆款商品 ID=12345」熱 Key，10000 併發壓測 TTL 到期瞬間 |
| 3-R-2 | 分散式鎖方案：記錄鎖等待時間分布、超時錯誤率 |
| 3-R-3 | 邏輯過期方案：商品詳情邏輯過期 = 5min，非同步更新執行緒 Pool |
| 3-R-4 | 秒殺活動開始前執行快取預熱：所有秒殺商品邏輯過期設定為活動結束後 1h |
| 3-R-5 | 商品價格異動時（運營改價）：觸發主動 expireAt 重置，強制非同步更新 |
| 3-R-6 | 非同步執行緒 Pool 監控：積壓任務數 > 100 時告警，避免執行緒池耗盡 |

**驗收指標：**
- 秒殺開始後 10 分鐘內，商品 DB QPS ≤ 核心執行緒數（= 非同步更新頻率）
- 用戶端 P999 Latency < 200ms（無鎖阻塞）

---

## 五、技術實作規格

```java
// Value 結構
@Data
public class CacheWrapper<T> {
    private T data;
    private LocalDateTime expireAt;
}

// 邏輯過期讀取（核心邏輯）
private static final ExecutorService CACHE_REBUILD_POOL =
    Executors.newFixedThreadPool(10);

public <T> T getWithLogicalExpiry(String key, Class<T> type,
                                   Duration logicalTtl,
                                   Supplier<T> dbLoader) {
    CacheWrapper<T> wrapper = redis.get(key, CacheWrapper.class);

    // Redis 完全不存在（熱 Key 預熱後應該不會發生）
    if (wrapper == null) return null;

    // 邏輯未過期，直接返回
    if (wrapper.getExpireAt().isAfter(LocalDateTime.now())) {
        return wrapper.getData();
    }

    // 邏輯已過期：非同步重建，立即返回舊資料
    String lockKey = "rebuild_lock:" + key;
    Boolean locked = redis.setIfAbsent(lockKey, "1", Duration.ofSeconds(30));

    if (Boolean.TRUE.equals(locked)) {
        // 搶到鎖，開啟非同步執行緒重建
        CACHE_REBUILD_POOL.submit(() -> {
            try {
                T freshData = dbLoader.get();
                CacheWrapper<T> newWrapper = new CacheWrapper<>();
                newWrapper.setData(freshData);
                newWrapper.setExpireAt(LocalDateTime.now().plus(logicalTtl));
                redis.set(key, newWrapper);  // 物理永不過期
            } finally {
                redis.delete(lockKey);
            }
        });
    }
    // 無論是否搶到鎖，立即返回舊資料（Stale-While-Revalidate）
    return wrapper.getData();
}
```

---

## 六、分散式鎖 vs 邏輯過期對比表

| 維度 | 分散式鎖 | 邏輯過期 |
|------|---------|---------|
| **一致性** | 強一致（重建完才返回新值） | 最終一致（重建期間返回舊值） |
| **可用性** | 低（鎖等待阻塞所有請求） | 高（所有請求立即返回） |
| **實作複雜度** | 中（需處理死鎖、鎖超時） | 中（需設計 Value 結構、執行緒池） |
| **適用場景** | 強一致要求（如金融交易定價） | 高可用優先（如商品詳情、庫存展示） |
| **DB 最大 QPS** | 1（鎖保護）但等待期間高 RT | = 非同步執行緒數（通常 1~5） |

---

## 七、壓測與指標設計

| 指標 | 工具 | 觀察點 |
|------|------|--------|
| P50/P99/P999 Latency | k6 | 熱 Key 失效瞬間的延遲分布 |
| DB QPS 峰值 | Prometheus | 失效後 30s 內 DB 收到的查詢數 |
| 執行緒池積壓 | JVM Metrics | 非同步更新任務隊列長度 |
| Stale Data 時長 | 自定義計數器 | 邏輯過期到新資料就緒的時間差 |
| 錯誤率 | APM | 分散式鎖方案的 Timeout / 503 率 |

---

## 八、交付物

- [ ] 壓測腳本：10000 併發打單一熱 Key（TTL 設為 5s 方便測試）
- [ ] 對比報告：分散式鎖 vs 邏輯過期的 Latency 分布圖（Heatmap）
- [ ] 邏輯過期通用工具類（泛型 CacheWrapper + SETNX 輕量互斥）
- [ ] 各產業快取預熱腳本（秒殺 / 班次切換 / 開市前）
- [ ] Stale Data 可容忍時長定義文件（按產業 / 業務場景分級）
