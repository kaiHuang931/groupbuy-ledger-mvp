using System.Text.RegularExpressions;
using GroupBuyLedger.Api.Contracts;
using GroupBuyLedger.Api.Data;
using GroupBuyLedger.Api.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GroupBuyLedger.Api.Modules;

/// <summary>
/// 限量下單核心引擎：負責冪等鍵防重、資料庫原子扣減庫存（防超賣）、伺服器重算總額與買家個資遮罩。
/// </summary>
public sealed partial class OrderLedgerModule
{
    private readonly LedgerDbContext _db;

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{8,100}$")]
    private static partial Regex IdempotencyKeyPattern();

    public OrderLedgerModule(LedgerDbContext db)
    {
        _db = db;
    }

    public async Task<OrderCreatedResponse> PlaceOrderAsync(
        string campaignCode,
        string? idempotencyKey,
        PlaceOrderRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || !IdempotencyKeyPattern().IsMatch(idempotencyKey.Trim()))
        {
            throw DomainException.BadRequest(
                "INVALID_IDEMPOTENCY_KEY",
                "下單請求必須於 Header 攜帶有效的 Idempotency-Key（8～100 碼英數字、底線或連字號）。");
        }

        // 縱深防禦：即使呼叫端繞過 HTTP 驗證層，領域模組本身仍強制驗證數量範圍，杜絕負數數量導致庫存倒灌
        if (request.Quantity is < 1 or > 100)
        {
            throw DomainException.BadRequest("INVALID_QUANTITY", "下單數量必須介於 1 到 100 之間。");
        }

        var normalizedCode = campaignCode.Trim().ToUpperInvariant();
        var cleanKey = idempotencyKey.Trim();
        var phoneLast3 = request.BuyerPhone[^3..];
        var fingerprint = SecurityPrimitives.ComputeOrderFingerprint(
            request.CampaignItemId,
            request.Quantity,
            request.BuyerName,
            phoneLast3);

        // 先查詢團購與商品基本資訊（唯讀）
        var campaign = await _db.Campaigns
            .AsNoTracking()
            .Include(c => c.Items)
            .FirstOrDefaultAsync(c => c.CampaignCode == normalizedCode, ct);

        if (campaign is null)
        {
            throw DomainException.NotFound("CAMPAIGN_NOT_FOUND", "找不到對應的團購活動。");
        }

        var item = campaign.Items.FirstOrDefault(i => i.Id == request.CampaignItemId);
        if (item is null)
        {
            throw DomainException.NotFound("ITEM_NOT_FOUND", "此團購活動中找不到指定的商品。");
        }

        // 先檢查冪等鍵是否已存在（快速路徑）
        var existingOrder = await FindExistingIdempotentOrderAsync(campaign.Id, cleanKey, ct);
        if (existingOrder is not null)
        {
            return BuildReplayOrThrowConflict(existingOrder, campaign, item.Name, fingerprint);
        }

        if (campaign.Status != CampaignStatus.Open || campaign.ExpiresAtUtc <= DateTime.UtcNow)
        {
            throw DomainException.Conflict("CAMPAIGN_CLOSED", "此團購活動已結團或超過收單期限，無法下單。");
        }

        // 針對 SQLite 高併發寫入鎖定（SQLITE_BUSY / SQLITE_LOCKED）提供有限次退避重試
        const int maxRetries = 6;
        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                return await ExecuteAtomicOrderTransactionAsync(
                    campaign,
                    item,
                    cleanKey,
                    fingerprint,
                    phoneLast3,
                    request,
                    ct);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < maxRetries - 1)
            {
                _db.ChangeTracker.Clear();
                await Task.Delay(Random.Shared.Next(15, 60) * (attempt + 1), ct);
            }
            catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
            {
                // 併發情境下相同 Idempotency-Key 撞到複合唯一索引：回滾後改查既有訂單
                _db.ChangeTracker.Clear();
                var racedOrder = await FindExistingIdempotentOrderAsync(campaign.Id, cleanKey, ct);
                if (racedOrder is not null)
                {
                    return BuildReplayOrThrowConflict(racedOrder, campaign, item.Name, fingerprint);
                }

                throw;
            }
        }

        throw DomainException.Conflict("CONCURRENT_BUSY", "目前搶購人潮較多，請使用相同 Idempotency-Key 稍後重試。");
    }

    public async Task<PublicOrderLookupResponse> LookupPublicOrderAsync(
        string orderLookupCode,
        string? buyerPhoneLast3,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(buyerPhoneLast3) || buyerPhoneLast3.Trim().Length != 3 || !buyerPhoneLast3.Trim().All(char.IsDigit))
        {
            throw DomainException.BadRequest("INVALID_PHONE_LAST3", "請提供下單手機末 3 碼數字進行查單驗證。");
        }

        var normalizedCode = orderLookupCode.Trim().ToUpperInvariant();
        var order = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Campaign)
            .Include(o => o.CampaignItem)
            .Include(o => o.PaymentReport)
            .FirstOrDefaultAsync(o => o.OrderLookupCode == normalizedCode, ct);

        if (order is null || !SecurityPrimitives.VerifySecret(buyerPhoneLast3.Trim(), order.BuyerPhoneLast3Hash))
        {
            throw DomainException.NotFound("ORDER_NOT_FOUND", "查無訂單或手機末三碼驗證不符。");
        }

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
            PaymentReport: order.PaymentReport is null
                ? null
                : new PaymentReportDto(
                    order.PaymentReport.BankAccountLast5,
                    order.PaymentReport.ReportedAmountTwd,
                    order.PaymentReport.AmountMatches,
                    order.PaymentReport.ReportedAtUtc));
    }

    private async Task<OrderCreatedResponse> ExecuteAtomicOrderTransactionAsync(
        Campaign campaign,
        CampaignItem item,
        string idempotencyKey,
        string fingerprint,
        string phoneLast3,
        PlaceOrderRequest request,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // 第一條 SQL 直接執行參數化條件式原子更新，立即取得寫鎖並確保庫存絕對不會扣成負數
        var affectedRows = await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             UPDATE CampaignItems
             SET RemainingStock = RemainingStock - {request.Quantity}
             WHERE Id = {item.Id}
               AND CampaignId = {campaign.Id}
               AND {request.Quantity} > 0
               AND RemainingStock >= {request.Quantity}
             """,
            ct);

        if (affectedRows == 0)
        {
            await tx.RollbackAsync(ct);
            throw DomainException.Conflict("OUT_OF_STOCK", "商品剩餘庫存不足，無法完成下單（防超賣機制已攔截）。");
        }

        // 伺服器端強制重算總金額，完全不信任客戶端傳入價格
        var totalAmount = checked(item.UnitPriceTwd * request.Quantity);

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CampaignId = campaign.Id,
            CampaignItemId = item.Id,
            OrderLookupCode = SecurityPrimitives.GenerateTokenCode("ORD", 10),
            IdempotencyKey = idempotencyKey,
            RequestFingerprint = fingerprint,
            BuyerName = request.BuyerName.Trim(),
            BuyerPhoneMasked = SecurityPrimitives.MaskPhone(request.BuyerPhone.Trim()),
            BuyerPhoneLast3Hash = SecurityPrimitives.HashSecret(phoneLast3),
            Quantity = request.Quantity,
            UnitPriceSnapshotTwd = item.UnitPriceTwd,
            TotalAmountTwd = totalAmount,
            Status = OrderStatus.PendingPayment,
            CreatedAtUtc = DateTime.UtcNow
        };

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new OrderCreatedResponse(
            OrderId: order.Id,
            OrderLookupCode: order.OrderLookupCode,
            CampaignCode: campaign.CampaignCode,
            ItemName: item.Name,
            Quantity: order.Quantity,
            UnitPriceSnapshotTwd: order.UnitPriceSnapshotTwd,
            TotalAmountTwd: order.TotalAmountTwd,
            BuyerName: order.BuyerName,
            BuyerPhoneMasked: order.BuyerPhoneMasked,
            Status: order.Status.ToString(),
            BankTransferHint: campaign.BankTransferHint,
            CreatedAtUtc: order.CreatedAtUtc,
            IsIdempotentReplay: false);
    }

    private Task<Order?> FindExistingIdempotentOrderAsync(Guid campaignId, string idempotencyKey, CancellationToken ct) =>
        _db.Orders
            .AsNoTracking()
            .Include(o => o.CampaignItem)
            .FirstOrDefaultAsync(o => o.CampaignId == campaignId && o.IdempotencyKey == idempotencyKey, ct);

    private static OrderCreatedResponse BuildReplayOrThrowConflict(
        Order existing,
        Campaign campaign,
        string fallbackItemName,
        string incomingFingerprint)
    {
        if (!string.Equals(existing.RequestFingerprint, incomingFingerprint, StringComparison.Ordinal))
        {
            throw DomainException.Conflict(
                "IDEMPOTENCY_KEY_REUSED_WITH_DIFFERENT_PAYLOAD",
                "相同的 Idempotency-Key 已用於不同的訂單內容，請更換新的 Idempotency-Key。");
        }

        return new OrderCreatedResponse(
            OrderId: existing.Id,
            OrderLookupCode: existing.OrderLookupCode,
            CampaignCode: campaign.CampaignCode,
            ItemName: existing.CampaignItem?.Name ?? fallbackItemName,
            Quantity: existing.Quantity,
            UnitPriceSnapshotTwd: existing.UnitPriceSnapshotTwd,
            TotalAmountTwd: existing.TotalAmountTwd,
            BuyerName: existing.BuyerName,
            BuyerPhoneMasked: existing.BuyerPhoneMasked,
            Status: existing.Status.ToString(),
            BankTransferHint: campaign.BankTransferHint,
            CreatedAtUtc: existing.CreatedAtUtc,
            IsIdempotentReplay: true);
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex) =>
        ex.InnerException is SqliteException sqliteEx && sqliteEx.SqliteErrorCode == 19;
}
