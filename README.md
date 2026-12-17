# GroupBuy Ledger — 社群團購「限量收單與後五碼對帳」防呆引擎（MVP）

> **彩虹小馬工作室（CHRISTY LOVE）後端工程師第一階段初試作品**  
> **應徵者**：黃其凱｜**應徵職務**：後端工程師  
> **技術棧**：C# / .NET 8（ASP.NET Core Web API）＋ EF Core SQLite ＋ JWT ＋ Swagger UI ＋ xUnit

---

## 一、四項繳交成果索引

| 交付物 | 檔案位置 | 說明 |
| :--- | :--- | :--- |
| **A. 產品提案（1～2 頁）** | 隨信檢附之統整 PDF（PART A） | 完整回答 Q1～Q5、真實競品公開連結比較、事實與假設區分、7～14 天驗證計畫 |
| **B. MVP 與程式碼** | `src/GroupBuyLedger.Api/`、`tests/GroupBuyLedger.Tests/`、本 `README.md` | 可一鍵啟動與重現的 .NET 8 後端 API、SQLite 資料層、種子測試資料與 9 項自動化整合測試 |
| **C. AI 使用與資安紀錄** | 隨信檢附之統整 PDF（PART C） | 4 項資安風險防護與自動化實測結果、代表性 AI 協作決策與真實踩坑修正紀錄 |
| **D. 成果展示（圖文＋腳本）** | 隨信檢附之統整 PDF（PART D） | 正常與異常情境逐步操作、6 張 Swagger UI 實機截圖、模擬範圍說明與 3～5 分鐘錄影逐字稿 |

---

## 二、核心業務與系統設計重點

本專案聚焦解決小型社群團購主三大核心痛點：**限量超賣、手滑重複下單、銀行後五碼人工對帳出錯**。

### 模組架構（深模組分層設計）

```
src/GroupBuyLedger.Api/
├── Domain/
│   ├── Entities.cs              # Host, Campaign, CampaignItem, Order, PaymentReport, ReconciliationAudit
│   ├── OrderStatus.cs           # 集中式訂單狀態機（OrderStateMachine）
│   └── DomainErrors.cs          # 領域例外型別（統一轉為 RFC 7807 ProblemDetails）
├── Data/
│   ├── LedgerDbContext.cs       # EF Core SQLite（唯一索引、複合冪等索引、外鍵約束）
│   └── SeedData.cs              # 本機開發／測試用虛構種子資料（兩位團主、限量團購與範例訂單）
├── Modules/
│   ├── AuthModule.cs            # PBKDF2-SHA256 密碼雜湊驗證 + JWT 簽發
│   ├── CampaignModule.cs        # 開團管理、團主多租戶查詢與庫存／金額彙整
│   ├── OrderLedgerModule.cs     # 限量原子扣庫存（防超賣）、Idempotency-Key 防重複、伺服器重算總額
│   ├── ReconciliationModule.cs  # 買家回報後五碼、防呆對帳狀態機、取消回補庫存與稽核日誌
│   └── SecurityPrimitives.cs    # 固定時間雜湊驗證、高熵代碼產生、手機遮罩、請求指紋計算
├── Endpoints/
│   ├── EndpointHelpers.cs       # 遞迴 DataAnnotations 驗證過濾器與 JWT 主體解析
│   └── ApiEndpoints.cs          # 薄路由層，負責 HTTP 對應與 OpenAPI 文件標註
└── Contracts/
    └── Dtos.cs                  # 請求／回應 DTO 與嚴格輸入驗證規則
```

### 關鍵工程與資安機制
1. **防超賣（原子條件扣減）**：於資料庫交易內直接執行參數化 `UPDATE CampaignItems SET RemainingStock = RemainingStock - @qty WHERE Id = @id AND @qty > 0 AND RemainingStock >= @qty`，搭配 SQLite WAL 模式與 `SQLITE_BUSY` 退避重試，經 10 執行緒併發搶購 3 件商品實測零超賣。
2. **冪等防重複下單**：下單強制攜帶 `Idempotency-Key` 並建立 `(CampaignId, IdempotencyKey)` 複合唯一索引；重送相同內容安全回傳原訂單（`200 OK` + `X-Idempotent-Replay: true`），同 Key 改內容則回傳 `409 Conflict`。
3. **防呆對帳狀態機**：未回報匯款不可核帳、金額不符時預設阻擋核帳（須標記 `FlagMismatch` 或明確 `allowMismatchOverride=true`）、已入帳訂單禁止重複核帳或取消、取消未付款訂單時原子回補庫存，所有對帳操作皆寫入不可變 `ReconciliationAudit`。
4. **多租戶隔離與縱深資安**：所有團主查詢皆於資料層強制綁定 `HostId`（阻絕跨團主 IDOR）；買家手機僅存遮罩格式與末三碼加鹽雜湊；JWT 密鑰改由環境變數注入（程式碼零硬編碼密鑰）；全域例外處理器對外僅輸出 RFC 7807 `ProblemDetails` 與 `traceId`。

---

## 三、環境需求與一鍵啟動

### 環境需求
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（本專案以 `.NET 8.0.428` 開發驗證，無需安裝外部資料庫）

### 環境變數（選填，參考 `.env.example`）
```bash
# 本機開發模式若未設定，啟動時會自動產生一次性記憶體隨機 JWT 密鑰（不硬編碼於程式碼中）
export JWT_SIGNING_KEY="請自行設定至少32字元以上的隨機字串"
```

### 1. 建置與執行全部自動化測試（含併發與 4 項資安實測）
```bash
dotnet test GroupBuyLedger.sln --verbosity normal
```

### 2. 本機一鍵啟動 API 與 Swagger UI
```bash
dotnet run --project src/GroupBuyLedger.Api
```
啟動後開啟瀏覽器前往 Swagger 互動測試頁面：
- **Swagger UI**：`http://localhost:5150/swagger`
- **健康檢查**：`http://localhost:5150/health`

---

## 四、可重現測試資料（Development / Testing 模式自動建立）

*(以下皆為本機展示用虛構資料，不含任何真實個資或正式密碼)*

| 類型 | 識別資訊 | 密碼／驗證資訊 | 用途說明 |
| :--- | :--- | :--- | :--- |
| **團主 A** | `host-a@demo.local` | `DemoHostA!2026` | 擁有預設限量團購與 2 筆範例訂單 |
| **團主 B** | `host-b@demo.local` | `DemoHostB!2026` | 用於驗證跨團主越權存取（IDOR）防護 |
| **團主 A 展示團** | 開團碼 `CMP-PEANUT2026`<br>CampaignId：`aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa`<br>ItemId：`aaaa0001-aaaa-aaaa-aaaa-aaaaaaaaaaaa` | — | 「新竹手工花生醬限量快閃團」單價 NT\$190、總量 5 罐、**剩餘庫存 2 罐** |
| **預設待對帳訂單** | 查單碼 `ORD-DEMO0001`<br>OrderId：`00000001-aaaa-aaaa-aaaa-aaaaaaaaaaaa` | 手機末 3 碼 `678` | 數量 2（NT\$380），已回報後五碼 `12345`，狀態 `PaymentReported` |
| **預設待付款訂單** | 查單碼 `ORD-DEMO0002`<br>OrderId：`00000002-aaaa-aaaa-aaaa-aaaaaaaaaaaa` | 手機末 3 碼 `321` | 數量 1（NT\$190），尚未回報匯款，狀態 `PendingPayment` |

> 若想重置測試資料，只需停止服務並刪除 `src/GroupBuyLedger.Api/data/groupbuy-ledger.db*` 後重新執行 `dotnet run` 即可還原初始狀態。

---

## 五、快速指令驗收步驟（正常與異常情境）

完整圖文截圖與回應紀錄請見隨信檢附之統整 PDF（PART D）；以下提供最短路徑快速驗證指令：

```bash
# 1. 團主 A 登入取得 JWT Token
TOKEN_A=$(curl -s -X POST http://localhost:5150/api/auth/login \
  -H "Content-Type: application/json" \
  -d '{"email":"host-a@demo.local","password":"DemoHostA!2026"}' | python3 -c "import sys,json; print(json.load(sys.stdin)['accessToken'])")

# 2. 【正常流程】買家下單 2 罐（剩餘庫存 2 -> 0，伺服器自動計算 190*2 = 380）
curl -i -X POST http://localhost:5150/api/public/campaigns/CMP-PEANUT2026/orders \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: quick-verify-order-01" \
  -d '{"campaignItemId":"aaaa0001-aaaa-aaaa-aaaa-aaaaaaaaaaaa","quantity":2,"buyerName":"林小華","buyerPhone":"0912345888"}'

# 3. 【異常情境 A：超賣攔截】另一位買家此時再下單 1 罐 -> 預期回傳 409 Conflict (OUT_OF_STOCK)
curl -i -X POST http://localhost:5150/api/public/campaigns/CMP-PEANUT2026/orders \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: quick-verify-order-02" \
  -d '{"campaignItemId":"aaaa0001-aaaa-aaaa-aaaa-aaaaaaaaaaaa","quantity":1,"buyerName":"遲到買家","buyerPhone":"0922111999"}'

# 4. 【異常情境 B：跨團主越權攔截】團主 B 嘗試讀取團主 A 的訂單 -> 預期回傳 404 Not Found
TOKEN_B=$(curl -s -X POST http://localhost:5150/api/auth/login \
  -H "Content-Type: application/json" \
  -d '{"email":"host-b@demo.local","password":"DemoHostB!2026"}' | python3 -c "import sys,json; print(json.load(sys.stdin)['accessToken'])")

curl -i http://localhost:5150/api/campaigns/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa/orders \
  -H "Authorization: Bearer $TOKEN_B"
```
