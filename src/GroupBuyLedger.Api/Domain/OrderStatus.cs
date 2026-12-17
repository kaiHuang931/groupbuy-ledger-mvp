namespace GroupBuyLedger.Api.Domain;

public enum CampaignStatus
{
    Open = 0,
    Closed = 1
}

public enum OrderStatus
{
    PendingPayment = 0,
    PaymentReported = 1,
    Paid = 2,
    AmountMismatch = 3,
    Cancelled = 4
}

public enum ReconciliationAction
{
    Approved = 0,
    FlaggedMismatch = 1,
    Cancelled = 2
}

/// <summary>
/// 集中管理訂單狀態機的合法轉換規則，避免狀態判斷散落在各端點。
/// </summary>
public static class OrderStateMachine
{
    public static bool CanReportPayment(OrderStatus current) =>
        current is OrderStatus.PendingPayment or OrderStatus.AmountMismatch;

    public static bool CanApprovePayment(OrderStatus current) =>
        current is OrderStatus.PaymentReported or OrderStatus.AmountMismatch;

    public static bool CanFlagMismatch(OrderStatus current) =>
        current is OrderStatus.PaymentReported;

    public static bool CanCancel(OrderStatus current) =>
        current is OrderStatus.PendingPayment or OrderStatus.PaymentReported or OrderStatus.AmountMismatch;
}
