using GroupBuyLedger.Api.Domain;
using GroupBuyLedger.Api.Modules;
using Microsoft.EntityFrameworkCore;

namespace GroupBuyLedger.Api.Data;

/// <summary>
/// 僅供本機開發與自動化驗收使用的虛構測試資料（非真實個資，不會在正式環境自動寫入）。
/// </summary>
public static class SeedData
{
    public static readonly Guid HostAId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid HostBId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public static readonly Guid DemoCampaignAId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    public static readonly Guid DemoItemAId = Guid.Parse("aaaa0001-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    public static readonly Guid DemoCampaignBId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    public static readonly Guid DemoItemBId = Guid.Parse("bbbb0001-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    public static readonly Guid DemoOrderReportedId = Guid.Parse("00000001-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    public static readonly Guid DemoOrderPendingId = Guid.Parse("00000002-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    public const string HostAEmail = "host-a@demo.local";
    public const string HostAPassword = "DemoHostA!2026";
    public const string HostBEmail = "host-b@demo.local";
    public const string HostBPassword = "DemoHostB!2026";

    public const string DemoCampaignACode = "CMP-PEANUT2026";
    public const string DemoCampaignBCode = "CMP-MATCHA2026";
    public const string DemoOrderReportedCode = "ORD-DEMO0001";
    public const string DemoOrderPendingCode = "ORD-DEMO0002";

    public static async Task InitializeAsync(LedgerDbContext db, bool seedDemoData)
    {
        await db.Database.EnsureCreatedAsync();

        // 啟用 SQLite WAL 模式與 busy_timeout，避免高併發寫入時發生鎖定失敗
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;");

        if (!seedDemoData || await db.Hosts.AnyAsync())
        {
            return;
        }

        var now = DateTime.UtcNow;

        var hostA = new Domain.Host
        {
            Id = HostAId,
            Email = HostAEmail,
            DisplayName = "小美團購主（展示帳號 A）",
            PasswordHash = SecurityPrimitives.HashSecret(HostAPassword),
            CreatedAtUtc = now
        };

        var hostB = new Domain.Host
        {
            Id = HostBId,
            Email = HostBEmail,
            DisplayName = "阿哲代購主（展示帳號 B）",
            PasswordHash = SecurityPrimitives.HashSecret(HostBPassword),
            CreatedAtUtc = now
        };

        var campaignA = new Campaign
        {
            Id = DemoCampaignAId,
            HostId = HostAId,
            CampaignCode = DemoCampaignACode,
            Title = "新竹手工花生醬限量快閃團（展示團）",
            BankTransferHint = "展示銀行 (808) 帳號尾號請參考團購公告（此為測試提示，非真實帳號）",
            Status = CampaignStatus.Open,
            ExpiresAtUtc = now.AddDays(7),
            CreatedAtUtc = now,
            Items =
            [
                new CampaignItem
                {
                    Id = DemoItemAId,
                    CampaignId = DemoCampaignAId,
                    Name = "顆粒花生醬 360g",
                    UnitPriceTwd = 190,
                    InitialStock = 5,
                    // 扣除以下兩筆預設訂單（2 + 1 = 3），剩餘 2 罐方便測試限量搶購與超賣
                    RemainingStock = 2
                }
            ]
        };

        var campaignB = new Campaign
        {
            Id = DemoCampaignBId,
            HostId = HostBId,
            CampaignCode = DemoCampaignBCode,
            Title = "宇治抹茶蛋捲限量團（Host B 隔離測試團）",
            BankTransferHint = "展示銀行 (013) 測試提示",
            Status = CampaignStatus.Open,
            ExpiresAtUtc = now.AddDays(7),
            CreatedAtUtc = now,
            Items =
            [
                new CampaignItem
                {
                    Id = DemoItemBId,
                    CampaignId = DemoCampaignBId,
                    Name = "濃厚抹茶蛋捲禮盒",
                    UnitPriceTwd = 320,
                    InitialStock = 10,
                    RemainingStock = 10
                }
            ]
        };

        var orderReported = new Order
        {
            Id = DemoOrderReportedId,
            CampaignId = DemoCampaignAId,
            CampaignItemId = DemoItemAId,
            OrderLookupCode = DemoOrderReportedCode,
            IdempotencyKey = "seed-order-0001",
            RequestFingerprint = SecurityPrimitives.ComputeOrderFingerprint(DemoItemAId, 2, "林測試", "678"),
            BuyerName = "林測試",
            BuyerPhoneMasked = "0912-***-678",
            BuyerPhoneLast3Hash = SecurityPrimitives.HashSecret("678"),
            Quantity = 2,
            UnitPriceSnapshotTwd = 190,
            TotalAmountTwd = 380,
            Status = OrderStatus.PaymentReported,
            CreatedAtUtc = now.AddHours(-2),
            PaymentReport = new PaymentReport
            {
                OrderId = DemoOrderReportedId,
                BankAccountLast5 = "12345",
                ReportedAmountTwd = 380,
                AmountMatches = true,
                ReportedAtUtc = now.AddHours(-1)
            }
        };

        var orderPending = new Order
        {
            Id = DemoOrderPendingId,
            CampaignId = DemoCampaignAId,
            CampaignItemId = DemoItemAId,
            OrderLookupCode = DemoOrderPendingCode,
            IdempotencyKey = "seed-order-0002",
            RequestFingerprint = SecurityPrimitives.ComputeOrderFingerprint(DemoItemAId, 1, "陳範例", "321"),
            BuyerName = "陳範例",
            BuyerPhoneMasked = "0988-***-321",
            BuyerPhoneLast3Hash = SecurityPrimitives.HashSecret("321"),
            Quantity = 1,
            UnitPriceSnapshotTwd = 190,
            TotalAmountTwd = 190,
            Status = OrderStatus.PendingPayment,
            CreatedAtUtc = now.AddMinutes(-30)
        };

        db.Hosts.AddRange(hostA, hostB);
        db.Campaigns.AddRange(campaignA, campaignB);
        db.Orders.AddRange(orderReported, orderPending);
        await db.SaveChangesAsync();
    }
}
