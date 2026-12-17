using GroupBuyLedger.Api.Contracts;
using GroupBuyLedger.Api.Data;
using GroupBuyLedger.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace GroupBuyLedger.Api.Modules;

/// <summary>
/// 團購開團管理與庫存／對帳彙整模組（強制依 HostId 隔離多租戶資料）。
/// </summary>
public sealed class CampaignModule
{
    private readonly LedgerDbContext _db;

    public CampaignModule(LedgerDbContext db)
    {
        _db = db;
    }

    public async Task<CampaignDto> CreateCampaignAsync(
        Guid hostId,
        CreateCampaignRequest request,
        CancellationToken ct)
    {
        if (request.ExpiresAtUtc <= DateTime.UtcNow)
        {
            throw DomainException.BadRequest("INVALID_EXPIRY", "結團時間必須晚於目前時間（UTC）。");
        }

        var campaign = new Campaign
        {
            Id = Guid.NewGuid(),
            HostId = hostId,
            CampaignCode = SecurityPrimitives.GenerateTokenCode("CMP", 10),
            Title = request.Title.Trim(),
            BankTransferHint = request.BankTransferHint.Trim(),
            Status = CampaignStatus.Open,
            ExpiresAtUtc = request.ExpiresAtUtc.ToUniversalTime(),
            CreatedAtUtc = DateTime.UtcNow,
            Items = request.Items.Select(item => new CampaignItem
            {
                Id = Guid.NewGuid(),
                Name = item.Name.Trim(),
                UnitPriceTwd = item.UnitPriceTwd,
                InitialStock = item.InitialStock,
                RemainingStock = item.InitialStock
            }).ToList()
        };

        _db.Campaigns.Add(campaign);
        await _db.SaveChangesAsync(ct);

        return MapCampaign(campaign);
    }

    public async Task<List<CampaignDto>> GetHostCampaignsAsync(Guid hostId, CancellationToken ct)
    {
        var campaigns = await _db.Campaigns
            .AsNoTracking()
            .Include(c => c.Items)
            .Where(c => c.HostId == hostId)
            .OrderByDescending(c => c.CreatedAtUtc)
            .ToListAsync(ct);

        return campaigns.Select(MapCampaign).ToList();
    }

    public async Task<CampaignDto> GetPublicCampaignAsync(string campaignCode, CancellationToken ct)
    {
        var normalized = campaignCode.Trim().ToUpperInvariant();
        var campaign = await _db.Campaigns
            .AsNoTracking()
            .Include(c => c.Items)
            .FirstOrDefaultAsync(c => c.CampaignCode == normalized, ct);

        if (campaign is null)
        {
            throw DomainException.NotFound("CAMPAIGN_NOT_FOUND", "找不到對應的團購活動。");
        }

        return MapCampaign(campaign);
    }

    public async Task<CampaignSummaryDto> GetCampaignSummaryAsync(
        Guid hostId,
        Guid campaignId,
        CancellationToken ct)
    {
        // 多租戶防護（防 IDOR）：在查詢條件強制綁定 HostId，他人即使猜中 campaignId 也無法讀取
        var campaign = await _db.Campaigns
            .AsNoTracking()
            .Include(c => c.Items)
            .Include(c => c.Orders)
            .FirstOrDefaultAsync(c => c.Id == campaignId && c.HostId == hostId, ct);

        if (campaign is null)
        {
            throw DomainException.NotFound("CAMPAIGN_NOT_FOUND_OR_FORBIDDEN", "找不到指定的團購活動，或您沒有存取權限。");
        }

        var orders = campaign.Orders;

        return new CampaignSummaryDto(
            CampaignId: campaign.Id,
            CampaignCode: campaign.CampaignCode,
            Title: campaign.Title,
            Status: campaign.Status.ToString(),
            TotalOrders: orders.Count,
            PendingPaymentCount: orders.Count(o => o.Status == OrderStatus.PendingPayment),
            PaymentReportedCount: orders.Count(o => o.Status == OrderStatus.PaymentReported),
            PaidCount: orders.Count(o => o.Status == OrderStatus.Paid),
            AmountMismatchCount: orders.Count(o => o.Status == OrderStatus.AmountMismatch),
            CancelledCount: orders.Count(o => o.Status == OrderStatus.Cancelled),
            ConfirmedPaidAmountTwd: orders.Where(o => o.Status == OrderStatus.Paid).Sum(o => o.TotalAmountTwd),
            ExpectedUnpaidAmountTwd: orders
                .Where(o => o.Status is OrderStatus.PendingPayment or OrderStatus.PaymentReported or OrderStatus.AmountMismatch)
                .Sum(o => o.TotalAmountTwd),
            Items: campaign.Items
                .OrderBy(i => i.Name)
                .Select(i => new CampaignItemDto(i.Id, i.Name, i.UnitPriceTwd, i.InitialStock, i.RemainingStock))
                .ToList());
    }

    private static CampaignDto MapCampaign(Campaign c) =>
        new(
            Id: c.Id,
            CampaignCode: c.CampaignCode,
            Title: c.Title,
            BankTransferHint: c.BankTransferHint,
            Status: c.Status.ToString(),
            ExpiresAtUtc: c.ExpiresAtUtc,
            CreatedAtUtc: c.CreatedAtUtc,
            Items: c.Items
                .OrderBy(i => i.Name)
                .Select(i => new CampaignItemDto(i.Id, i.Name, i.UnitPriceTwd, i.InitialStock, i.RemainingStock))
                .ToList());
}
