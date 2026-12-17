using System.ComponentModel.DataAnnotations;
using GroupBuyLedger.Api.Domain;

namespace GroupBuyLedger.Api.Contracts;

// 注意：C# positional record 的屬性驗證必須明確標註 [property: ...]，否則屬性只會掛在建構子參數上，
// 導致 Validator.TryValidateObject 靜默跳過驗證！

// ===== Auth =====

public sealed record LoginRequest(
    [property: Required, EmailAddress, MaxLength(120)] string Email,
    [property: Required, MinLength(6), MaxLength(100)] string Password);

public sealed record LoginResponse(
    string AccessToken,
    string TokenType,
    DateTime ExpiresAtUtc,
    Guid HostId,
    string DisplayName,
    string Email);

// ===== Campaign =====

public sealed record CreateCampaignItemRequest(
    [property: Required, MinLength(1), MaxLength(80)] string Name,
    [property: Range(1, 500_000)] int UnitPriceTwd,
    [property: Range(1, 10_000)] int InitialStock);

public sealed record CreateCampaignRequest(
    [property: Required, MinLength(2), MaxLength(120)] string Title,
    [property: Required, MinLength(2), MaxLength(200)] string BankTransferHint,
    DateTime ExpiresAtUtc,
    [property: Required, MinLength(1), MaxLength(20)] List<CreateCampaignItemRequest> Items);

public sealed record CampaignItemDto(
    Guid Id,
    string Name,
    int UnitPriceTwd,
    int InitialStock,
    int RemainingStock);

public sealed record CampaignDto(
    Guid Id,
    string CampaignCode,
    string Title,
    string BankTransferHint,
    string Status,
    DateTime ExpiresAtUtc,
    DateTime CreatedAtUtc,
    List<CampaignItemDto> Items);

public sealed record CampaignSummaryDto(
    Guid CampaignId,
    string CampaignCode,
    string Title,
    string Status,
    int TotalOrders,
    int PendingPaymentCount,
    int PaymentReportedCount,
    int PaidCount,
    int AmountMismatchCount,
    int CancelledCount,
    int ConfirmedPaidAmountTwd,
    int ExpectedUnpaidAmountTwd,
    List<CampaignItemDto> Items);

// ===== Order (Public & Host) =====

public sealed record PlaceOrderRequest(
    [property: Required] Guid CampaignItemId,
    [property: Range(1, 100)] int Quantity,
    [property: Required, MinLength(1), MaxLength(60)] string BuyerName,
    [property: Required, RegularExpression(@"^09\d{8}$", ErrorMessage = "手機號碼須為台灣 10 碼格式（例如 0912345678）。")]
    string BuyerPhone);

public sealed record OrderCreatedResponse(
    Guid OrderId,
    string OrderLookupCode,
    string CampaignCode,
    string ItemName,
    int Quantity,
    int UnitPriceSnapshotTwd,
    int TotalAmountTwd,
    string BuyerName,
    string BuyerPhoneMasked,
    string Status,
    string BankTransferHint,
    DateTime CreatedAtUtc,
    bool IsIdempotentReplay);

public sealed record PaymentReportDto(
    string BankAccountLast5,
    int ReportedAmountTwd,
    bool AmountMatches,
    DateTime ReportedAtUtc);

public sealed record ReconciliationAuditDto(
    Guid Id,
    string Action,
    string FromStatus,
    string ToStatus,
    string Note,
    DateTime CreatedAtUtc);

public sealed record HostOrderDto(
    Guid OrderId,
    string OrderLookupCode,
    Guid CampaignItemId,
    string ItemName,
    string BuyerName,
    string BuyerPhoneMasked,
    int Quantity,
    int UnitPriceSnapshotTwd,
    int TotalAmountTwd,
    string Status,
    DateTime CreatedAtUtc,
    PaymentReportDto? PaymentReport,
    List<ReconciliationAuditDto> Audits);

public sealed record PublicOrderLookupResponse(
    string OrderLookupCode,
    string CampaignTitle,
    string ItemName,
    int Quantity,
    int TotalAmountTwd,
    string BuyerName,
    string BuyerPhoneMasked,
    string Status,
    DateTime CreatedAtUtc,
    PaymentReportDto? PaymentReport);

// ===== Payment Report & Reconciliation =====

public sealed record SubmitPaymentReportRequest(
    [property: Required, RegularExpression(@"^\d{3}$", ErrorMessage = "請提供下單手機末 3 碼數字。")]
    string BuyerPhoneLast3,
    [property: Required, RegularExpression(@"^\d{5}$", ErrorMessage = "銀行帳號後五碼必須為 5 位數字。")]
    string BankAccountLast5,
    [property: Range(1, 5_000_000)] int ReportedAmountTwd);

public sealed record ReconcileOrderRequest(
    [property: Required] ReconciliationDecision Decision,
    [property: MaxLength(200)] string? Note,
    /// <summary>當買家回報金額與應付金額不符時，須明確設為 true 才允許人工覆核入帳</summary>
    bool AllowMismatchOverride = false);

public enum ReconciliationDecision
{
    Approve = 0,
    FlagMismatch = 1
}

public sealed record CancelOrderRequest(
    [property: MaxLength(200)] string? Reason);
