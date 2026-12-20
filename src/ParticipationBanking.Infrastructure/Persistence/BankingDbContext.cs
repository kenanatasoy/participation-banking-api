using Microsoft.EntityFrameworkCore;
using ParticipationBanking.Application;
using ParticipationBanking.Domain;
using ParticipationBanking.Infrastructure.Messaging;

namespace ParticipationBanking.Infrastructure.Persistence;

public sealed class BankingDbContext(DbContextOptions<BankingDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<Posting> Postings => Set<Posting>();

    public DbSet<PostingLine> PostingLines => Set<PostingLine>();

    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    public DbSet<ProfitDistributionRun> ProfitDistributionRuns => Set<ProfitDistributionRun>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Account>(e =>
        {
            e.ToTable("Accounts");
            e.HasKey(a => a.Id);
            e.Property(a => a.Iban).HasMaxLength(26).IsRequired();
            e.HasIndex(a => a.Iban).IsUnique();
            e.Property(a => a.OwnerId).HasMaxLength(100).IsRequired();
            e.HasIndex(a => a.OwnerId);
            e.Property(a => a.Type).HasConversion<string>().HasMaxLength(20);
            e.Property(a => a.SystemKind).HasConversion<string>().HasMaxLength(20);
            e.Property(a => a.Currency).HasConversion<string>().HasMaxLength(3);
            e.Property(a => a.Status).HasConversion<string>().HasMaxLength(10);
            e.Property(a => a.Balance).HasPrecision(19, 2);

            // uint + IsRowVersion maps to PostgreSQL's system column xmin: optimistic concurrency for free.
            e.Property(a => a.Version).IsRowVersion();

            // Exactly one system account per kind and currency.
            e.HasIndex(a => new { a.SystemKind, a.Currency })
                .IsUnique()
                .HasFilter("\"SystemKind\" <> 'None'");
            e.Ignore(a => a.IsSystem);
        });

        model.Entity<Posting>(e =>
        {
            e.ToTable("Postings");
            e.HasKey(p => p.Id);
            e.Property(p => p.Type).HasConversion<string>().HasMaxLength(20);
            e.Property(p => p.Currency).HasConversion<string>().HasMaxLength(3);
            e.Property(p => p.Description).HasMaxLength(140).IsRequired();
            e.HasMany(p => p.Lines).WithOne().HasForeignKey(l => l.PostingId).OnDelete(DeleteBehavior.Restrict);
            e.Navigation(p => p.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        model.Entity<PostingLine>(e =>
        {
            e.ToTable("PostingLines");
            e.HasKey(l => l.Id);
            e.Property(l => l.Amount).HasPrecision(19, 2);
            e.Property(l => l.BalanceAfter).HasPrecision(19, 2);
            e.HasOne<Account>().WithMany().HasForeignKey(l => l.AccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(l => new { l.AccountId, l.BookedAt });
        });

        model.Entity<IdempotencyRecord>(e =>
        {
            e.ToTable("IdempotencyRecords");
            e.HasKey(r => new { r.OwnerId, r.Key });
            e.Property(r => r.OwnerId).HasMaxLength(100);
            e.Property(r => r.Key).HasMaxLength(100);
            e.Property(r => r.RequestHash).HasMaxLength(64).IsRequired();
        });

        model.Entity<ProfitDistributionRun>(e =>
        {
            e.ToTable("ProfitDistributionRuns");
            e.HasKey(r => r.Id);
            e.Property(r => r.Currency).HasConversion<string>().HasMaxLength(3);
            e.Property(r => r.PoolProfit).HasPrecision(19, 2);
            e.Property(r => r.Distributed).HasPrecision(19, 2);
            e.HasIndex(r => new { r.Currency, r.PeriodStart, r.PeriodEnd }).IsUnique();
        });

        model.Entity<OutboxMessage>(e =>
        {
            e.ToTable("OutboxMessages");
            e.HasKey(m => m.Id);
            e.Property(m => m.Type).HasMaxLength(100).IsRequired();
            e.Property(m => m.Payload).HasColumnType("jsonb").IsRequired();
            e.Property(m => m.LastError).HasMaxLength(2000);
            e.HasIndex(m => m.OccurredAt).HasFilter("\"ProcessedAt\" IS NULL");
        });
    }
}
