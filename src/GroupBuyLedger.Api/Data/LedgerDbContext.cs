using GroupBuyLedger.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace GroupBuyLedger.Api.Data;

public sealed class LedgerDbContext : DbContext
{
    public LedgerDbContext(DbContextOptions<LedgerDbContext> options) : base(options)
    {
    }

    public DbSet<Domain.Host> Hosts => Set<Domain.Host>();
    public DbSet<Campaign> Campaigns => Set<Campaign>();
    public DbSet<CampaignItem> CampaignItems => Set<CampaignItem>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<PaymentReport> PaymentReports => Set<PaymentReport>();
    public DbSet<ReconciliationAudit> ReconciliationAudits => Set<ReconciliationAudit>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Domain.Host>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.Email).IsUnique();
            entity.Property(x => x.Email).HasMaxLength(120).IsRequired();
            entity.Property(x => x.DisplayName).HasMaxLength(80).IsRequired();
            entity.Property(x => x.PasswordHash).HasMaxLength(256).IsRequired();
        });

        modelBuilder.Entity<Campaign>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.CampaignCode).IsUnique();
            entity.HasIndex(x => x.HostId);
            entity.Property(x => x.CampaignCode).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(120).IsRequired();
            entity.Property(x => x.BankTransferHint).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(24);

            entity.HasOne(x => x.Host)
                .WithMany(h => h.Campaigns)
                .HasForeignKey(x => x.HostId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CampaignItem>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.CampaignId);
            entity.Property(x => x.Name).HasMaxLength(80).IsRequired();

            entity.HasOne(x => x.Campaign)
                .WithMany(c => c.Items)
                .HasForeignKey(x => x.CampaignId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Order>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.OrderLookupCode).IsUnique();
            // 複合唯一索引：同一團購內同一個 Idempotency-Key 絕對只會產生一筆訂單
            entity.HasIndex(x => new { x.CampaignId, x.IdempotencyKey }).IsUnique();
            entity.HasIndex(x => x.Status);

            entity.Property(x => x.OrderLookupCode).HasMaxLength(32).IsRequired();
            entity.Property(x => x.IdempotencyKey).HasMaxLength(100).IsRequired();
            entity.Property(x => x.RequestFingerprint).HasMaxLength(128).IsRequired();
            entity.Property(x => x.BuyerName).HasMaxLength(60).IsRequired();
            entity.Property(x => x.BuyerPhoneMasked).HasMaxLength(20).IsRequired();
            entity.Property(x => x.BuyerPhoneLast3Hash).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(24);

            entity.HasOne(x => x.Campaign)
                .WithMany(c => c.Orders)
                .HasForeignKey(x => x.CampaignId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.CampaignItem)
                .WithMany()
                .HasForeignKey(x => x.CampaignItemId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PaymentReport>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.OrderId).IsUnique();
            entity.HasIndex(x => x.BankAccountLast5);
            entity.Property(x => x.BankAccountLast5).HasMaxLength(5).IsRequired();

            entity.HasOne(x => x.Order)
                .WithOne(o => o.PaymentReport)
                .HasForeignKey<PaymentReport>(x => x.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReconciliationAudit>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.OrderId);
            entity.Property(x => x.Action).HasConversion<string>().HasMaxLength(24);
            entity.Property(x => x.FromStatus).HasConversion<string>().HasMaxLength(24);
            entity.Property(x => x.ToStatus).HasConversion<string>().HasMaxLength(24);
            entity.Property(x => x.Note).HasMaxLength(200);

            entity.HasOne(x => x.Order)
                .WithMany(o => o.Audits)
                .HasForeignKey(x => x.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
