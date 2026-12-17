namespace GroupBuyLedger.Api.Domain;

/// <summary>
/// 團主帳號實體（每個團主僅能存取與對帳自己建立的團購與訂單）
/// </summary>
public sealed class Host
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public List<Campaign> Campaigns { get; set; } = [];
}

/// <summary>
/// 團購開團實體
/// </summary>
public sealed class Campaign
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HostId { get; set; }
    /// <summary>對外公開的下單代碼（非遞增 ID，降低列舉風險）</summary>
    public string CampaignCode { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string BankTransferHint { get; set; } = string.Empty;
    public CampaignStatus Status { get; set; } = CampaignStatus.Open;
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public Host Host { get; set; } = null!;
    public List<CampaignItem> Items { get; set; } = [];
    public List<Order> Orders { get; set; } = [];
}

/// <summary>
/// 團購商品與限量庫存實體
/// </summary>
public sealed class CampaignItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CampaignId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int UnitPriceTwd { get; set; }
    public int InitialStock { get; set; }
    public int RemainingStock { get; set; }

    public Campaign Campaign { get; set; } = null!;
}

/// <summary>
/// 買家團購訂單實體
/// </summary>
public sealed class Order
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CampaignId { get; set; }
    public Guid CampaignItemId { get; set; }
    /// <summary>高熵隨機查單碼，供買家回報後五碼與查單</summary>
    public string OrderLookupCode { get; set; } = string.Empty;
    /// <summary>買家端冪等鍵，防止重複點擊導致重複下單與超扣庫存</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    /// <summary>請求指紋（商品 + 數量 + 買家），防止相同 Idempotency-Key 被誤用於不同內容</summary>
    public string RequestFingerprint { get; set; } = string.Empty;
    public string BuyerName { get; set; } = string.Empty;
    /// <summary>僅保存遮罩後的手機號碼供顯示（例如 0912-***-678），不存明文手機降低個資風險</summary>
    public string BuyerPhoneMasked { get; set; } = string.Empty;
    /// <summary>手機末三碼的加鹽雜湊，用於驗證買家回報匯款／查單身分</summary>
    public string BuyerPhoneLast3Hash { get; set; } = string.Empty;
    public int Quantity { get; set; }
    /// <summary>下單當下的商品單價快照（由伺服器從資料庫讀取）</summary>
    public int UnitPriceSnapshotTwd { get; set; }
    /// <summary>由伺服器重算的應付總額（單價 * 數量）</summary>
    public int TotalAmountTwd { get; set; }
    public OrderStatus Status { get; set; } = OrderStatus.PendingPayment;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public Campaign Campaign { get; set; } = null!;
    public CampaignItem CampaignItem { get; set; } = null!;
    public PaymentReport? PaymentReport { get; set; }
    public List<ReconciliationAudit> Audits { get; set; } = [];
}

/// <summary>
/// 買家匯款後五碼回報實體（每筆訂單保留最新一次回報）
/// </summary>
public sealed class PaymentReport
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrderId { get; set; }
    public string BankAccountLast5 { get; set; } = string.Empty;
    public int ReportedAmountTwd { get; set; }
    public bool AmountMatches { get; set; }
    public DateTime ReportedAtUtc { get; set; } = DateTime.UtcNow;

    public Order Order { get; set; } = null!;
}

/// <summary>
/// 團主對帳與取消的不可變稽核紀錄
/// </summary>
public sealed class ReconciliationAudit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrderId { get; set; }
    public Guid HostId { get; set; }
    public ReconciliationAction Action { get; set; }
    public OrderStatus FromStatus { get; set; }
    public OrderStatus ToStatus { get; set; }
    public string Note { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public Order Order { get; set; } = null!;
}
