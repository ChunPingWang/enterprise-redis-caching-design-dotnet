# PoC-02｜緩存穿透（Cache Penetration）

> **對應影片：** 「初学者才缓存空值，解决缓存穿透问题！」  
> **核心論點：** 快取空值（Cache Null）是初學者解法，面對隨機化攻擊（每次不同 Key）  
> 無效，且大量空值佔用記憶體，甚至加速 Redis OOM。  
> **工程級正解：** 布隆過濾器（Bloom Filter）＋ 閘道層請求合法性校驗 ＋ 業務 ID 規則前置攔截

---

## 一、問題定義

| 項目 | 說明 |
|------|------|
| **現象** | 查詢 Redis 不存在、DB 也不存在的 Key，每次請求都直接打穿至 DB |
| **觸發來源 A** | 黑產/爬蟲：故意偽造不存在的 ID 進行高頻查詢 |
| **觸發來源 B** | 業務誤操作：程式邏輯錯誤導致查詢不合法 ID |
| **初學者誤區** | 將 null 結果寫入 Redis（TTL 短），若攻擊者每次換不同 Key，仍然全部穿透 DB；且大量空值 Key 消耗 Redis 記憶體 |

---

## 二、解法對比

```
┌──────────────────────────────────────────────────────────────┐
│           初學者解法（Cache Null Value）                       │
│  DB 查無結果 → 寫入 Redis: SET key "" EX 60                   │
│  缺陷：攻擊者換用隨機 key，全部穿透 DB；                        │
│        大量空值佔用 Redis 記憶體，壓縮正常資料空間              │
└──────────────────────────────────────────────────────────────┘

┌──────────────────────────────────────────────────────────────┐
│           工程級正解                                           │
│  1. Bloom Filter：O(1) 判斷 Key 是否可能存在                   │
│  2. 閘道層規則過濾：ID 格式校驗（長度/前綴/校驗碼）              │
│  3. 頻率限制：同 IP/Token 高頻不存在 Key 查詢觸發封鎖           │
│  4. 對帳補充：DB 新增資料時同步更新 Bloom Filter               │
└──────────────────────────────────────────────────────────────┘
```

---

## 三、Bloom Filter 原理確認

```
寫入：將每個合法 Key 通過 K 個 Hash 函數映射到 Bitmap 的 K 個位置，置 1
查詢：對目標 Key 計算 K 個 Hash 位置，全部為 1 → 可能存在；任一為 0 → 必定不存在

誤判特性：
  - 說「存在」：可能誤判（False Positive），但機率可控（通常 < 1%）
  - 說「不存在」：必定正確（No False Negative）
  → 完全符合快取穿透攔截需求
```

---

## 四、產業場景設計

### 🏦 銀行業

**業務場景：** 黑產批次偽造不存在的帳號 ID / 貸款申請單號，高頻查詢徵信系統，每次請求穿透至核心 DB，消耗查詢資源，同時試探帳號是否存在（資安風險）。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 2-B-1 | 模擬每秒 1000 筆偽造帳號查詢，確認 DB 壓力基線 |
| 2-B-2 | 實作「快取空值」方案，測試攻擊者換隨機帳號時的穿透率 |
| 2-B-3 | 建置 Bloom Filter（帳號 ID 集合），誤判率設定 ≤ 0.1% |
| 2-B-4 | 設計帳號 ID 格式規則校驗（長度 / 校驗碼）於閘道層攔截 |
| 2-B-5 | 新帳戶開立時非同步更新 Bloom Filter（EventBus 串接） |
| 2-B-6 | 資安整合：同一 IP 超過 100 次不存在查詢，觸發風控封鎖 |

**特別考量（銀行合規）：**
- Bloom Filter 誤判（合法帳號被判為不存在）需設計 Fallback：進入完整查詢鏈路
- 帳號資料屬敏感資訊，Bloom Filter 只存 Hash 值，不存明文

**驗收指標：**
- 偽造帳號查詢攔截率 ≥ 99.9%（對應誤判率 ≤ 0.1%）
- 核心 DB QPS 因穿透產生的增量 = 0

---

### 🏭 製造業

**業務場景：** 第三方系統（客戶 ERP / 供應商系統）傳入不存在的料號（Part Number）或工單號查詢庫存，可能因對接系統 BUG 或主動探測，導致高頻穿透 WMS / ERP DB。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 2-M-1 | 模擬每秒 500 筆不存在料號查詢（料號格式符合規範但不存在） |
| 2-M-2 | 實作「快取空值」方案，分析記憶體消耗速率 |
| 2-M-3 | 建置 Bloom Filter（現有料號主檔 BOM，約 50 萬筆） |
| 2-M-4 | 閘道層：料號格式正則校驗（如 `[A-Z]{2}[0-9]{8}`），不符即拒絕 |
| 2-M-5 | 新料號入 BOM 時，觸發 Bloom Filter 增量更新（ERP 觸發 Event） |
| 2-M-6 | 供應商 API Token 維度限流：10 分鐘內超過 50 次不存在查詢，暫停服務 |

**驗收指標：**
- 不合法料號查詢攔截率 ≥ 99%
- WMS DB 不存在料號造成的查詢量歸零

---

### 🛒 零售業

**業務場景：** 競品爬蟲或惡意機器人高頻查詢不存在的商品 SKU ID，試圖分析庫存策略；或用戶輸入錯誤商品連結，大量請求打穿商品 DB。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 2-R-1 | 模擬 10 個爬蟲 Bot，每秒各發 200 次不存在 SKU 查詢 |
| 2-R-2 | 量化「快取空值」方案的 Redis 記憶體消耗（預估 1 億個空 Key） |
| 2-R-3 | 建置 Bloom Filter（上架商品 SKU，約 500 萬筆），誤判率 ≤ 0.5% |
| 2-R-4 | CDN 層：SKU ID 格式校驗（純數字 / 特定前綴），不符即 CDN 直接 4xx |
| 2-R-5 | 大促前重建 Bloom Filter（商品下架 / 新品上架同步刷新機制） |
| 2-R-6 | Bot 識別：User-Agent + 行為特徵 → 封禁 IP，不進入快取層 |

**驗收指標：**
- 爬蟲攻擊下 DB 穿透量 = 0
- 誤判（正常商品被攔截）率 ≤ 0.5%，需提供 Fallback 查詢路徑

---

## 五、Bloom Filter 參數調校

```
參數公式：
  n = 預期元素數量
  p = 誤判率（False Positive Rate）

  最優 Bitmap 大小：m = -n * ln(p) / (ln(2))^2
  最優 Hash 函數數：k = (m/n) * ln(2)

各產業建議配置：
┌────────┬────────┬──────────┬───────┬────────┬──────────┐
│  產業  │   n    │    p     │   m   │   k    │ 記憶體   │
├────────┼────────┼──────────┼───────┼────────┼──────────┤
│  銀行  │  100 萬 │  0.1%   │ 14.4M │   10   │ 1.8 MB   │
│  製造  │  50 萬  │  0.1%   │  7.2M │   10   │  0.9 MB  │
│  零售  │ 500 萬  │  0.5%   │ 55.7M │    8   │  6.9 MB  │
└────────┴────────┴──────────┴───────┴────────┴──────────┘
```

---

## 六、技術實作規格

```java
// 使用 Redisson RBloomFilter
RBloomFilter<String> bloomFilter = redisson.getBloomFilter("product:bloom");
bloomFilter.tryInit(5_000_000L, 0.005);  // n=500萬, p=0.5%

// 查詢流程
public ProductDTO getProduct(String skuId) {
    // 1. 閘道層格式校驗（在 Filter/Interceptor 中）
    if (!isValidSkuFormat(skuId)) {
        throw new IllegalArgumentException("Invalid SKU format");
    }

    // 2. Bloom Filter 前置攔截
    if (!bloomFilter.contains(skuId)) {
        return null;  // 必定不存在，直接返回，不查 Redis / DB
    }

    // 3. 查 Redis
    ProductDTO cached = redis.get("product:" + skuId);
    if (cached != null) return cached;

    // 4. 查 DB（Bloom Filter 判定可能存在，但可能是誤判）
    ProductDTO product = db.findBySku(skuId);
    if (product != null) {
        redis.set("product:" + skuId, product, Duration.ofHours(2));
    }
    // 注意：DB 也不存在時，不寫 Redis（Bloom Filter 已攔截大多數）
    return product;
}

// 新商品上架時更新 Bloom Filter
@EventListener(ProductCreatedEvent.class)
public void onProductCreated(ProductCreatedEvent event) {
    bloomFilter.add(event.getSkuId());
}
```

---

## 七、壓測與指標設計

| 指標 | 工具 | 觀察點 |
|------|------|--------|
| DB 穿透 QPS | Prometheus | 不存在 Key 實際到達 DB 的次數 |
| Bloom Filter 誤判率 | 自定義計數器 | FP / Total Bloom Hit 次數比 |
| Redis 記憶體 | redis-cli INFO memory | used_memory 在攻擊前後對比 |
| 閘道攔截率 | Nginx / API Gateway log | 格式不合法請求比率 |
| 封鎖觸發次數 | 風控系統 | 同 IP 高頻觸發封鎖事件數 |

---

## 八、交付物

- [ ] 壓測腳本：模擬隨機 Key 攻擊（確認快取空值的失效性）
- [ ] Bloom Filter 初始化腳本：從 DB 全量載入合法 ID
- [ ] 對比報告：快取空值 vs Bloom Filter 在攻擊下的 DB QPS 對比
- [ ] Bloom Filter 動態更新機制設計文件
- [ ] 各產業 ID 格式校驗規則清單
