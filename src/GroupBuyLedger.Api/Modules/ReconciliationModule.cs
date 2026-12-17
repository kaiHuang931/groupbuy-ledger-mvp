using System.Text.RegularExpressions;
using GroupBuyLedger.Api.Contracts;
using GroupBuyLedger.Api.Data;
using GroupBuyLedger.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace GroupBuyLedger.Api.Modules;

/// <summary>
/// 匯款後五碼回報與團主防呆對帳模組（含狀態機約束、金額比對、取消回補庫存與多租戶隔離）。
/// </summary>
public sealed partial class ReconciliationModule
{
    private readonly LedgerDbContext _db;

    [GeneratedRegex(@"^\d{1,5}$")]
    private static partial Regex DigitsFilterPattern();

    public ReconciliationModule(LedgerDbContext db)
    {
        _db = db;
    }

    public async Task<PublicOrderLookupResponse> SubmitPaymentReportAsync(
        string orderLookupCode,
        SubmitPaymentReportRequest request,
        CancellationToken ct)
    {
        var normalizedCode = orderLookupCode.Trim().ToUpperInvariant();
        var order = await _db.Orders
            .Include(o => o.Campaign)
            .Include(o => o.CampaignItem)
            .Include(o => o.PaymentReport)
            .FirstOrDefaultAsync(o => o.OrderLookupCode == normalizedCode, ct);

        if (order is null || !SecurityPrimitives.VerifySecret(request.BuyerPhoneLast3.Trim(), order.BuyerPhoneLast3Hash))
        {
            throw DomainException.NotFound("ORDER_NOT_FOUND", "查無訂單或手機末三碼驗證不符。");
        }

        if (!OrderStateMachine.CanReportPayment(order.Status))
        {
            throw DomainException.Conflict(
                "INVALID_ORDER_STATE",
                $"訂單目前狀態為 {order.Status}，無法回報匯款資訊（已核帳或已取消訂單不可重複回報）。");
        }

        var amountMatches = request.ReportedAmountTwd == order.TotalAmountTwd;
        var now = DateTime.UtcNow;

        if (order.PaymentReport is null)
        {
            var report = new PaymentReport
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                BankAccountLast5 = request.BankAccountLast5.Trim(),
                ReportedAmountTwd = request.ReportedAmountTwd,
                AmountMatches = amountMatches,
                ReportedAtUtc = now
            };
            order.PaymentReport = report;
            _db.PaymentReports.Add(report);
        }
        else
        {
            order.PaymentReport.BankAccountLast5 = request.BankAccountLast5.Trim();
            order.PaymentReport.ReportedAmountTwd = request.ReportedAmountTwd;
            order.PaymentReport.AmountMatches = amountMatches;
            order.PaymentReport.ReportedAtUtc = now;
        }

        order.Status = OrderStatus.PaymentReported;
        await _db.SaveChangesAsync(ct);

        return new PublicOrderLookupResponse(
            OrderLookupCode: order.OrderLookupCode,
            CampaignTitle: order.Campaign.Title,
            ItemName: order.CampaignItem.Name,
            Quantity: order.Quantity,
            TotalAmountTwd: order.TotalAmountTwd,
            BuyerName: order.BuyerName,
            BuyerPhoneMasked: order.BuyerPhoneMasked,
            Status: order.Status.ToString(),
            CreatedAtUtc: order.CreatedAtUtc,
            PaymentReport: new PaymentReportDto(
                order.PaymentReport.BankAccountLast5,
                order.PaymentReport.ReportedAmountTwd,
                order.PaymentReport.AmountMatches,
                order.PaymentReport.ReportedAtUtc));
    }

    public async Task<List<HostOrderDto>> GetHostOrdersAsync(
        Guid hostId,
        Guid campaignId,
        string? statusFilter,
        string? bankAccountLast5,
        CancellationToken ct)
    {
        // 多租戶歸屬驗證（防 IDOR）
        var ownsCampaign = await _db.Campaigns
            .AsNoTracking()
            .AnyAsync(c => c.Id == campaignId && c.HostId == hostId, ct);

        if (!ownsCampaign)
        {
            throw DomainException.NotFound("CAMPAIGN_NOT_FOUND_OR_FORBIDDEN", "找不到指定的團購活動，或您沒有存取權限。");
        }

        var query = _db.Orders
            .AsNoTracking()
            .Include(o => o.CampaignItem)
            .Include(o => o.PaymentReport)
            .Include(o => o.Audits)
            .Where(o => o.CampaignId == campaignId);

        if (!string.IsNullOrWhiteSpace(statusFilter))
        {
            if (!Enum.TryParse<OrderStatus>(statusFilter.Trim(), ignoreCase: true, out var parsedStatus))
            {
                throw DomainException.BadRequest("INVALID_STATUS_FILTER", "無效的訂單狀態篩選條件。");
            }

            query = query.Where(o => o.Status == parsedStatus);
        }

        if (!string.IsNullOrWhiteSpace(bankAccountLast5))
        {
            var cleanLast5 = bankAccountLast5.Trim();
            if (!DigitsFilterPattern().IsMatch(cleanLast5))
            {
                throw DomainException.BadRequest("INVALID_LAST5_FILTER", "後五碼篩選僅接受 1～5 位純數字。");
            }

            // 參數化 LINQ 查詢，阻絕 SQL Injection
            query = query.Where(o => o.PaymentReport != null && o.PaymentReport.BankAccountLast5.Contains(cleanLast5));
        }

        var orders = await query
            .OrderByDescending(o => o.CreatedAtUtc)
            .ToListAsync(ct);

        return orders.Select(MapHostOrder).ToList();
    }

    public async Task<HostOrderDto> ReconcileOrderAsync(
        Guid hostId,
        Guid campaignId,
        Guid orderId,
        ReconcileOrderRequest request,
        CancellationToken ct)
    {
        // 在單一查詢中同時驗證 OrderId、CampaignId 與 Campaign.HostId
        var order = await _db.Orders
            .Include(o => o.Campaign)
            .Include(o => o.CampaignItem)
            .Include(o => o.PaymentReport)
            .Include(o => o.Audits)
            .FirstOrDefaultAsync(
                o => o.Id == orderId && o.CampaignId == campaignId && o.Campaign.HostId == hostId,
                ct);

        if (order is null)
        {
            throw DomainException.NotFound("ORDER_NOT_FOUND_OR_FORBIDDEN", "找不到指定的訂單，或您沒有對帳權限。");
        }

        var previousStatus = order.Status;

        if (request.Decision == ReconciliationDecision.Approve)
        {
            if (!OrderStateMachine.CanApprovePayment(order.Status))
            {
                throw DomainException.Conflict(
                    "INVALID_RECONCILE_TRANSITION",
                    $"訂單目前狀態為 {order.Status}，不可核帳入帳（防止未匯款誤入帳或已入帳重複核銷）。");
            }

            if (order.PaymentReport is null)
            {
                throw DomainException.Conflict("PAYMENT_REPORT_MISSING", "買家尚未回報轉帳後五碼，無法核帳。");
            }

            if (!order.PaymentReport.AmountMatches && !request.AllowMismatchOverride)
            {
                throw DomainException.Conflict(
                    "AMOUNT_MISMATCH_CONFIRMATION_REQUIRED",
                    $"買家回報金額（NT${order.PaymentReport.ReportedAmountTwd}）與應付金額（NT${order.TotalAmountTwd}）不符；請改標記 FlagMismatch，或確認補款後以 allowMismatchOverride=true 人工覆核。");
            }

            order.Status = OrderStatus.Paid;
            var approveAudit = new ReconciliationAudit
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                HostId = hostId,
                Action = ReconciliationAction.Approved,
                FromStatus = previousStatus,
                ToStatus = OrderStatus.Paid,
                Note = string.IsNullOrWhiteSpace(request.Note)
                    ? (order.PaymentReport.AmountMatches ? "核對後五碼與金額相符，完成入帳" : "人工覆核金額差異後入帳")
                    : request.Note.Trim(),
                CreatedAtUtc = DateTime.UtcNow
            };
            _db.ReconciliationAudits.Add(approveAudit);
        }
        else if (request.Decision == ReconciliationDecision.FlagMismatch)
        {
            if (!OrderStateMachine.CanFlagMismatch(order.Status))
            {
                throw DomainException.Conflict(
                    "INVALID_MISMATCH_TRANSITION",
                    $"訂單目前狀態為 {order.Status}，僅待對帳（PaymentReported）狀態可標記金額不符。");
            }

            order.Status = OrderStatus.AmountMismatch;
            var mismatchAudit = new ReconciliationAudit
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                HostId = hostId,
                Action = ReconciliationAction.FlaggedMismatch,
                FromStatus = previousStatus,
                ToStatus = OrderStatus.AmountMismatch,
                Note = string.IsNullOrWhiteSpace(request.Note) ? "標記匯款金額不符，待買家確認補款" : request.Note.Trim(),
                CreatedAtUtc = DateTime.UtcNow
            };
            _db.ReconciliationAudits.Add(mismatchAudit);
        }
        else
        {
            throw DomainException.BadRequest("INVALID_DECISION", "不支援的對帳決策類型。");
        }

        await _db.SaveChangesAsync(ct);
        return MapHostOrder(order);
    }

    public async Task<HostOrderDto> CancelOrderAsync(
        Guid hostId,
        Guid campaignId,
        Guid orderId,
        CancelOrderRequest? request,
        CancellationToken ct)
    {
        var order = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Campaign)
            .Include(o => o.CampaignItem)
            .Include(o => o.PaymentReport)
            .Include(o => o.Audits)
            .FirstOrDefaultAsync(
                o => o.Id == orderId && o.CampaignId == campaignId && o.Campaign.HostId == hostId,
                ct);

        if (order is null)
        {
            throw DomainException.NotFound("ORDER_NOT_FOUND_OR_FORBIDDEN", "找不到指定的訂單，或您沒有取消權限。");
        }

        if (!OrderStateMachine.CanCancel(order.Status))
        {
            throw DomainException.Conflict(
                "CANNOT_CANCEL_ORDER",
                $"訂單目前狀態為 {order.Status}，已入帳或已取消訂單不可再次取消。");
        }

        var previousStatus = order.Status;
        var cancelledStatus = OrderStatus.Cancelled.ToString();
        var paidStatus = OrderStatus.Paid.ToString();

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // 條件式原子更新訂單狀態，防止並發取消導致重複回補庫存
        var updatedOrders = await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             UPDATE Orders
             SET Status = {cancelledStatus}
             WHERE Id = {order.Id}
               AND Status <> {cancelledStatus}
               AND Status <> {paidStatus}
             """,
            ct);

        if (updatedOrders == 0)
        {
            await tx.RollbackAsync(ct);
            throw DomainException.Conflict("CANNOT_CANCEL_ORDER", "訂單狀態已變更，無法取消。");
        }

        // 原子回補庫存，但不超過初始庫存上限
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             UPDATE CampaignItems
             SET RemainingStock = MIN(InitialStock, RemainingStock + {order.Quantity})
             WHERE Id = {order.CampaignItemId}
             """,
            ct);

        var audit = new ReconciliationAudit
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            HostId = hostId,
            Action = ReconciliationAction.Cancelled,
            FromStatus = previousStatus,
            ToStatus = OrderStatus.Cancelled,
            Note = string.IsNullOrWhiteSpace(request?.Reason) ? "團主取消未付款訂單並回補庫存" : request.Reason.Trim(),
            CreatedAtUtc = DateTime.UtcNow
        };

        _db.ReconciliationAudits.Add(audit);
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        order.Status = OrderStatus.Cancelled;
        order.Audits.Add(audit);
        return MapHostOrder(order);
    }

    private static HostOrderDto MapHostOrder(Order o) =>
        new(
            OrderId: o.Id,
            OrderLookupCode: o.OrderLookupCode,
            CampaignItemId: o.CampaignItemId,
            ItemName: o.CampaignItem.Name,
            BuyerName: o.BuyerName,
            BuyerPhoneMasked: o.BuyerPhoneMasked,
            Quantity: o.Quantity,
            UnitPriceSnapshotTwd: o.UnitPriceSnapshotTwd,
            TotalAmountTwd: o.TotalAmountTwd,
            Status: o.Status.ToString(),
            CreatedAtUtc: o.CreatedAtUtc,
            PaymentReport: o.PaymentReport is null
                ? null
                : new PaymentReportDto(
                    o.PaymentReport.BankAccountLast5,
                    o.PaymentReport.ReportedAmountTwd,
                    o.PaymentReport.AmountMatches,
                    o.PaymentReport.ReportedAtUtc),
            Audits: o.Audits
                .OrderByDescending(a => a.CreatedAtUtc)
                .Select(a => new ReconciliationAuditDto(
                    a.Id,
                    a.Action.ToString(),
                    a.FromStatus.ToString(),
                    a.ToStatus.ToString(),
                    a.Note,
                    a.CreatedAtUtc))
                .ToList());
}
