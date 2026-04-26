# PoC-06｜Redis Key 過期與記憶體管理

> **對應影片：** 「Redis Key过期，内存会立即释放吗？」  
> **核心論點：** Redis Key 設定 TTL 後並不立即釋放記憶體，採用  
> 「惰性刪除（Lazy Expiration）+ 定期刪除（Active Expiration）」雙機制，  
> 大量過期 Key 未被即時清理會導致記憶體持續佔用，生產環境需理解 maxmemory 淘汰策略以避免 OOM。

---

## 一、Redis Key 過期機制確認

| 機制 | 說明 |
|------|------|
| **惰性刪除** | 訪問 Key 時才檢查是否過期，過期則刪除並返回 nil；長時間未訪問的 Key 佔用記憶體不釋放 |
| **定期刪除** | Redis 每 100ms 掃描一批（預設 20 個）過期 Key 並刪除；無法掃描全量 |
| **兩者結合** | 過期 Key 可能在 TTL 到期後數秒甚至數分鐘才被真正刪除 |
| **maxmemory 觸發** | 記憶體達到 maxmemory 上限時，依淘汰策略（LRU/LFU/TTL/Random）主動驅逐 Key |

---

## 二、淘汰策略對比

| 策略 | 說明 | 適用場景 |
|------|------|---------|
| `noeviction` | 記憶體滿時拒絕寫入（返回 OOM Error） | 資料不能丟失（銀行） |
| `allkeys-lru` | 淘汰全部 Key 中最久未使用的 | 通用快取場景 |
| `volatile-lru` | 只淘汰有 TTL 的 Key 中最久未使用的 | 混合使用場景（部分 Key 永不過期） |
| `allkeys-lfu` | 淘汰全部 Key 中訪問頻率最低的（Redis 4.0+） | 熱點資料保留需求高 |
| `volatile-ttl` | 優先淘汰剩餘 TTL 最短的 Key | 快取有明確時效性 |
| `allkeys-random` | 隨機淘汰 | 效能優先，不在乎哪些被淘汰 |

---

## 三、產業場景設計

### 🏦 銀行業

**業務場景：** 核心系統 Redis 記憶體使用率逐漸上升，運維發現大量已過期的 Session Token / 交易狀態 Key 仍佔用記憶體，高峰期記憶體水位超過 80% 觸發 OOM 風險。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 6-B-1 | 寫入 100 萬個帶 TTL 的 Session Key，觀察 TTL 到期後記憶體釋放速度（惰性+定期刪除） |
| 6-B-2 | 調整 `hz`（掃描頻率）從預設 10 調至 20，量化對 CPU 和記憶體釋放速度的影響 |
| 6-B-3 | 銀行建議策略：`noeviction`，避免重要業務資料被隱性淘汰；需搭配記憶體容量規劃 |
| 6-B-4 | 設計記憶體水位預警：used_memory > 70% maxmemory 時告警，提前人工清理或擴容 |
| 6-B-5 | 識別記憶體大 Key（BIGKEY 掃描）：單個 Key > 1MB，列出報告並優化資料結構 |
| 6-B-6 | Session Key 設計優化：Token 到期後主動 DEL（業務層控制）而非依賴 TTL 惰性刪除 |

**驗收指標：**
- TTL 到期後 5 分鐘內，過期 Key 記憶體釋放率 ≥ 90%
- 記憶體水位監控響應時間 < 1 分鐘（告警到通知）

---

### 🏭 製造業

**業務場景：** MES 系統快取大量設備狀態 Key（TTL = 30s），設備離線後 Key 過期，但因訪問量低（惰性刪除觸發率低），大量設備狀態 Key 殘留記憶體，記憶體緩慢洩漏。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 6-M-1 | 模擬 1000 台設備的狀態 Key（TTL = 30s），設備全部停機後觀察記憶體釋放曲線 |
| 6-M-2 | 對比三種場景的記憶體釋放速度：高訪問（惰性快）、低訪問（惰性慢）、主動刪除 |
| 6-M-3 | 製造業建議策略：`volatile-lru`，確保有 TTL 的設備狀態 Key 在記憶體壓力下被優先淘汰 |
| 6-M-4 | 設計「設備下線清除」機制：MES 收到設備下線事件時，主動 DEL 對應 Key（不等 TTL） |
| 6-M-5 | 分析 Key 分布：使用 `SCAN` + `OBJECT ENCODING` 分析各類 Key 的記憶體佔用比例 |
| 6-M-6 | 設備狀態 Key 改用 Hash 結構：`HSET device:status field value`（減少 Key 數量） |

**驗收指標：**
- 設備全部下線後 60s 內，Redis 記憶體下降至基線（-80%）
- Big Key 掃描：無單 Key > 500KB

---

### 🛒 零售業

**業務場景：** 大促後商品快取、活動規則快取等大量 Key 集中過期，Redis 記憶體短時間不釋放，同時新商品快取寫入導致記憶體超過 maxmemory，觸發 `allkeys-lru` 淘汰熱點商品快取，造成快取命中率驟降。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 6-R-1 | 模擬大促結束後 100 萬個商品快取集中過期，觀察記憶體釋放時間線 |
| 6-R-2 | 測試 `allkeys-lru` vs `allkeys-lfu` 策略在大促後快取命中率的差異 |
| 6-R-3 | 零售建議策略：`allkeys-lfu`（Redis 4.0+），保留高頻訪問的熱點商品 Key |
| 6-R-4 | 大促後主動清理：非同步 Cleanup Job，掃描並 DEL 已過期活動規則 Key |
| 6-R-5 | 記憶體碎片率監控：`mem_fragmentation_ratio` > 1.5 時觸發 `MEMORY PURGE`（Redis 4.0+） |
| 6-R-6 | maxmemory 動態調整：大促期間臨時擴大 maxmemory，大促後收縮，搭配監控 |

**驗收指標：**
- 大促後記憶體在 30 分鐘內釋放至正常水位
- `allkeys-lfu` 策略下，熱點商品快取命中率 ≥ 95%（不被淘汰）

---

## 四、關鍵參數與指令

```bash
# 查看記憶體使用詳情
redis-cli INFO memory

# 關鍵欄位：
# used_memory          實際使用記憶體
# used_memory_rss      OS 分配給 Redis 的實體記憶體
# mem_fragmentation_ratio  碎片率（> 1.5 需關注）
# expired_keys         已刪除的過期 Key 數量（監控此值趨勢）
# evicted_keys         被淘汰的 Key 數量（> 0 表示記憶體壓力大）

# 調整掃描頻率（不重啟）
redis-cli CONFIG SET hz 20

# 設定 maxmemory 與策略
redis-cli CONFIG SET maxmemory 8gb
redis-cli CONFIG SET maxmemory-policy allkeys-lfu

# Big Key 掃描
redis-cli --bigkeys

# 記憶體碎片整理
redis-cli MEMORY PURGE

# 手動觸發 Key 過期掃描（測試用）
redis-cli DEBUG SLEEP 0
```

---

## 五、記憶體管理最佳實踐矩陣

| 場景 | 推薦淘汰策略 | TTL 管理方式 | 主動清理 |
|------|------------|------------|---------|
| 銀行核心業務 | `noeviction` | 業務層主動 DEL | 是（Log out 即刪除） |
| 製造業設備狀態 | `volatile-lru` | TTL = 30s | 是（設備下線 Event） |
| 零售商品快取 | `allkeys-lfu` | TTL = 2h | 是（大促後 Cleanup Job） |
| 通用會話管理 | `volatile-lru` | TTL = 30min | 是（登出即刪除） |

---

## 六、監控指標清單

| 指標 | 採集方式 | 告警條件 |
|------|---------|---------|
| `used_memory` / `maxmemory` | Redis INFO | > 75% 警告，> 90% 緊急 |
| `mem_fragmentation_ratio` | Redis INFO | > 1.5 觸發整理 |
| `expired_keys`（速率） | Prometheus Counter | 突然下降（掃描停止） |
| `evicted_keys`（速率） | Prometheus Counter | > 0/min 告警 |
| `keyspace_misses` 比率 | Redis INFO | > 10% 告警 |

---

## 七、交付物

- [ ] 實驗報告：惰性刪除 vs 定期刪除在不同訪問頻率下的記憶體釋放速度對比圖
- [ ] 各淘汰策略壓測報告：命中率 / 記憶體使用率對比
- [ ] Big Key 掃描腳本 + 優化建議（依產業分類）
- [ ] 記憶體水位監控 Dashboard（Grafana）
- [ ] 各產業 maxmemory 容量規劃公式文件
