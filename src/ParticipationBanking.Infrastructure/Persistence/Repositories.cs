using Microsoft.EntityFrameworkCore;
using Npgsql;
using ParticipationBanking.Application;
using ParticipationBanking.Domain;

namespace ParticipationBanking.Infrastructure.Persistence;

internal sealed class AccountRepository(BankingDbContext db) : IAccountRepository
{
    public Task<Account?> GetAsync(Guid id, CancellationToken ct) =>
        db.Accounts.FirstOrDefaultAsync(a => a.Id == id, ct);

    public Task<Account?> GetByIbanAsync(string iban, CancellationToken ct) =>
        db.Accounts.FirstOrDefaultAsync(a => a.Iban == iban, ct);

    public async Task<Account> GetSystemAccountAsync(SystemAccountKind kind, Currency currency, CancellationToken ct) =>
        await db.Accounts.FirstOrDefaultAsync(a => a.SystemKind == kind && a.Currency == currency, ct)
        ?? throw new InvalidOperationException($"System account {kind}/{currency} is missing. Was the database initialised?");

    public async Task<IReadOnlyList<Account>> ListByOwnerAsync(string ownerId, CancellationToken ct) =>
        await db.Accounts.AsNoTracking().Where(a => a.OwnerId == ownerId).OrderBy(a => a.OpenedAt).ToListAsync(ct);

    public async Task<IReadOnlyList<Account>> ListActiveParticipationAccountsAsync(Currency currency, CancellationToken ct) =>
        await db.Accounts
            .Where(a => a.Type == AccountType.Participation && a.Currency == currency && a.Status == AccountStatus.Active)
            .ToListAsync(ct);

    public void Add(Account account) => db.Accounts.Add(account);
}

internal sealed class PostingRepository(BankingDbContext db) : IPostingRepository
{
    public void Add(Posting posting) => db.Postings.Add(posting);

    public Task<Posting?> GetAsync(Guid id, CancellationToken ct) =>
        db.Postings.AsNoTracking().Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == id, ct);

    public async Task<IReadOnlyList<PostingLine>> GetLinesSinceAsync(IReadOnlyCollection<Guid> accountIds, DateTimeOffset from, CancellationToken ct)
    {
        var ids = accountIds.ToArray();
        return await db.PostingLines.AsNoTracking()
            .Where(l => ids.Contains(l.AccountId) && l.BookedAt >= from)
            .OrderBy(l => l.BookedAt)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<StatementLine>> GetStatementAsync(Guid accountId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        await db.PostingLines.AsNoTracking()
            .Where(l => l.AccountId == accountId && l.BookedAt >= from && l.BookedAt < to)
            .Join(db.Postings.AsNoTracking(), l => l.PostingId, p => p.Id, (l, p) => new { l, p })
            .OrderBy(x => x.l.BookedAt)
            .Select(x => new StatementLine(x.p.Id, x.p.Type, x.p.Description, x.l.Amount, x.l.BalanceAfter, x.l.BookedAt))
            .ToListAsync(ct);
}

internal sealed class IdempotencyStore(BankingDbContext db) : IIdempotencyStore
{
    public Task<IdempotencyRecord?> FindAsync(string ownerId, string key, CancellationToken ct) =>
        db.IdempotencyRecords.AsNoTracking().FirstOrDefaultAsync(r => r.OwnerId == ownerId && r.Key == key, ct);

    public void Add(IdempotencyRecord record) => db.IdempotencyRecords.Add(record);
}

internal sealed class ProfitDistributionRuns(BankingDbContext db) : IProfitDistributionRuns
{
    public Task<bool> ExistsAsync(Currency currency, DateTimeOffset periodStart, DateTimeOffset periodEnd, CancellationToken ct) =>
        db.ProfitDistributionRuns.AnyAsync(r => r.Currency == currency && r.PeriodStart == periodStart && r.PeriodEnd == periodEnd, ct);

    public void Add(ProfitDistributionRun run) => db.ProfitDistributionRuns.Add(run);
}

internal sealed class EfUnitOfWork(BankingDbContext db) : IUnitOfWork
{
    private const string UniqueViolation = "23505";

    public async Task SaveChangesAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConcurrencyConflictException(ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure })
        {
            throw new ConcurrencyConflictException(ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: UniqueViolation } pg
                                           && (pg.TableName == "IdempotencyRecords" || (pg.ConstraintName?.Contains("IdempotencyRecords", StringComparison.Ordinal) ?? false)))
        {
            throw new DuplicateIdempotencyKeyException(ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: UniqueViolation } pg
                                           && (pg.TableName == "ProfitDistributionRuns" || (pg.ConstraintName?.Contains("ProfitDistributionRuns", StringComparison.Ordinal) ?? false)))
        {
            throw new DomainException("already_distributed", "Profit for this period and currency was already distributed.");
        }
    }

    public void Reset() => db.ChangeTracker.Clear();
}

internal sealed class SystemClock : IClock
{
    // PostgreSQL timestamptz keeps microseconds; trim so values round-trip exactly.
    public DateTimeOffset UtcNow
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            return now.AddTicks(-(now.Ticks % 10));
        }
    }
}

internal sealed class RandomAccountNumberGenerator : IAccountNumberGenerator
{
    // 16-digit account numbers; the unique index on IBAN guards against the (negligible) chance of a collision.
    public long Next() => Random.Shared.NextInt64(1_000_000_000_000_000, 10_000_000_000_000_000);
}
