# PoC-04｜Redis Cluster 高可用設計

> **對應影片：** 「面试官：Redis Cluster是如何实现高可用的？」  
> **核心論點：** Redis Cluster 透過 Hash Slot（16384 槽）分片 + Gossip 協議探活 +  
> 主從自動 Failover 實現高可用，但 Failover 期間存在資料遺失窗口（AOF / RDB 非同步複製 GAP），  
> 生產環境必須明確定義 RPO / RTO 並設計對應的容錯策略。

---

## 一、Redis Cluster 核心機制確認

| 機制 | 說明 |
|------|------|
| **Hash Slot** | 16384 個槽，Key 透過 CRC16 % 16384 分配到對應槽 |
| **Gossip 協議** | 節點間互相探活，叢集狀態變更透過 Gossip 傳播（最終一致） |
| **主從複製** | 每個 Master 至少 1 個 Replica，複製為非同步（可能有 GAP） |
| **Failover 觸發** | Master 超過 cluster-node-timeout（預設 15s）未回應，Replica 發起投票選主 |
| **資料遺失風險** | Failover 前主從複製的 GAP 資料，新主上線後永久遺失 |
| **腦裂防護** | cluster-require-full-coverage = yes（預設），部分節點失聯時拒絕服務 |

---

## 二、Failover 時間線

```
T+0s   Master 宕機
T+15s  cluster-node-timeout 到達，Replica 確認 Master 失聯
T+17s  Replica 向其他 Master 請求投票（選主）
T+19s  獲得多數投票，新 Master 上線
T+20s  叢集狀態更新，客戶端 MOVED/ASK 重定向生效

RTO ≈ 20s（影響期間所有對應 Slot 的請求均失敗）
RPO = 宕機前 N 秒的非同步複製 GAP（視網路 / 寫入頻率而定）
```

---

## 三、產業場景設計

### 🏦 銀行業

**業務場景：** 核心交易系統使用 Redis Cluster 快取帳戶餘額、交易流水狀態、Session Token。主節點故障期間，ATM / 網銀 / 行動銀行可能無法查詢帳戶，影響客戶體驗與監管合規。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 4-B-1 | 建置 6 節點 Cluster（3 Master + 3 Replica），模擬生產架構 |
| 4-B-2 | 模擬 Master-1 宕機，記錄 Failover 時間（T+0 到叢集恢復） |
| 4-B-3 | 量化 Failover 期間的資料遺失量（RDB + AOF 複製 GAP 分析） |
| 4-B-4 | 設計雙 DC 部署：同城主備，跨 AZ Replica 分布策略 |
| 4-B-5 | 客戶端重試策略：Jedis Cluster / Lettuce 的 MOVED 重定向重試次數配置 |
| 4-B-6 | 監管合規：Failover 期間交易拒絕 vs 接受舊快取的業務決策文件 |

**特別考量：**
- 銀行通常要求 RTO < 30s，RPO = 0（零資料遺失）
- RPO = 0 需搭配同步複製（cluster-repl-diskless-sync），但會降低寫入效能
- 建議：核心交易資料走 DB 主從同步（強一致），Redis 僅快取非核心查詢

**驗收指標：**
- Failover 完成時間 < 20s
- 客戶端錯誤率（CLUSTERDOWN 期間）< 0.1%（需客戶端 Retry）

---

### 🏭 製造業

**業務場景：** MES 系統的生產指令下發、設備即時狀態快取依賴 Redis Cluster。主節點故障期間，自動化產線可能收不到停機指令，導致品質異常或安全事故。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 4-M-1 | 建置 Cluster，模擬工廠網路抖動（節點間 packet loss 30%）時的 Gossip 穩定性 |
| 4-M-2 | 測試 cluster-node-timeout 從預設 15s 調整至 5s 的 Failover 速度提升效果 |
| 4-M-3 | 模擬「腦裂」場景：網路分區後，兩個 Master 同時收到寫入 |
| 4-M-4 | 設計產線維度的 Hash Tag 策略：`{line_A}:order:xxx` 確保同產線資料在同一 Slot |
| 4-M-5 | 製造業特殊需求：設備停機指令必須持久化，Redis 作為指令佇列時需評估 AOF fsync 策略 |
| 4-M-6 | 本地快取（Caffeine）兜底：Redis 故障時，MES 端讀取本地最後一版設備狀態 |

**驗收指標：**
- 工廠網路抖動下，Cluster 不發生誤 Failover（False Failover）
- 主節點故障到產線收到「暫停生產」指令 < 30s

---

### 🛒 零售業

**業務場景：** 大促期間流量峰值是平日 100 倍，Redis Cluster 承擔庫存快取、購物車、活動規則等核心業務。節點故障需在 10s 內恢復，否則訂單系統全面 500。

**設計要點：**

| 工項 | 說明 |
|------|------|
| 4-R-1 | 大促前壓測：確認 Cluster 各節點 CPU / 記憶體在預估峰值流量下的水位 |
| 4-R-2 | 線上擴容模擬：動態新增節點（Hash Slot 重新分配），驗證對業務的影響 |
| 4-R-3 | 模擬 Master 宕機，同時大促流量持續，記錄訂單成功率曲線 |
| 4-R-4 | 熱點 Slot 識別：大促期間某些商品 SKU 集中在少數 Slot，設計 Hash Tag 分散 |
| 4-R-5 | 客戶端策略：Lettuce Cluster 的 Read From Replica 設定（讀寫分離降低 Master 壓力） |
| 4-R-6 | 降級策略：Redis 完全不可用時，本地 Caffeine 快取兜底 60s，超過後返回靜態頁面 |

**驗收指標：**
- 大促模擬中 Failover 期間訂單成功率 ≥ 99%（客戶端 Retry + 降級）
- Slot 重新分配期間對業務無感知（零停機擴容）

---

## 四、Cluster 關鍵配置參數

```conf
# redis.conf 關鍵參數
cluster-enabled yes
cluster-config-file nodes.conf
cluster-node-timeout 15000           # Failover 觸發時間（ms）
cluster-replica-validity-factor 10   # Replica 資料新鮮度判斷
cluster-migration-barrier 1          # 主從遷移門檻
cluster-require-full-coverage yes    # 部分節點失聯時是否拒絕服務

# 銀行業建議調整
cluster-node-timeout 5000            # 縮短 Failover 觸發時間
repl-diskless-sync yes               # 無盤同步，降低複製延遲
min-replicas-to-write 1              # 至少 1 個 Replica 確認才返回成功（犧牲效能換一致性）

# 零售業大促建議調整
cluster-node-timeout 10000           # 避免網路抖動誤觸發
lazyfree-lazy-expire yes             # 非同步刪除過期 Key，減少主執行緒阻塞
```

---

## 五、Hash Slot 重分配對業務影響測試

```
測試步驟：
1. 初始狀態：3 Master，各持有 ~5461 Slots
2. 新增第 4 個 Master 節點
3. 使用 redis-cli --cluster reshard 遷移 4096 Slots
4. 觀察遷移期間的指標：
   - 客戶端 MOVED 錯誤率（應 = 0，客戶端自動重定向）
   - 遷移速度（bytes/sec）
   - 業務 API P99 Latency 是否受影響

預期結果：
   - Slot 遷移期間，客戶端透明處理 MOVED，業務無感知
   - Latency 增加 < 5ms（多一次重定向）
```

---

## 六、監控告警基準指標清單

| 指標 | 告警閾值 | 說明 |
|------|---------|------|
| `cluster_state` | ≠ ok | 叢集狀態異常立即告警 |
| `cluster_slots_fail` | > 0 | 有 Slot 無法服務 |
| Failover 次數 | > 0/day | 非計劃性 Failover |
| Replication Lag | > 10ms | 主從複製延遲，RPO 風險 |
| 節點記憶體使用率 | > 75% | OOM 風險 |
| 連線數 | > 80% maxclients | 連線池即將耗盡 |
| `keyspace_misses` | > 5% | 快取命中率下降 |

---

## 七、交付物

- [ ] Docker Compose：6 節點 Redis Cluster 實驗環境
- [ ] Failover 測試腳本：模擬節點宕機並記錄恢復時間
- [ ] 壓測報告：Failover 期間各產業業務指標對比
- [ ] Hash Tag 設計規範文件（各產業 Key 命名規範）
- [ ] Cluster 監控 Dashboard（Grafana）
- [ ] 生產環境 Cluster 配置基準清單（含各產業差異化調整）
