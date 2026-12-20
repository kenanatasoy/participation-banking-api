using ParticipationBanking.Domain;

namespace ParticipationBanking.Application;

public interface IAccountRepository
{
    Task<Account?> GetAsync(Guid id, CancellationToken ct);

    Task<Account?> GetByIbanAsync(string iban, CancellationToken ct);

    Task<Account> GetSystemAccountAsync(SystemAccountKind kind, Currency currency, CancellationToken ct);

    Task<IReadOnlyList<Account>> ListByOwnerAsync(string ownerId, CancellationToken ct);

    Task<IReadOnlyList<Account>> ListActiveParticipationAccountsAsync(Currency currency, CancellationToken ct);

    void Add(Account account);
}

public interface IPostingRepository
{
    void Add(Posting posting);

    Task<Posting?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Ledger lines of the given accounts booked at or after <paramref name="from"/>.</summary>
    Task<IReadOnlyList<PostingLine>> GetLinesSinceAsync(IReadOnlyCollection<Guid> accountIds, DateTimeOffset from, CancellationToken ct);

    Task<IReadOnlyList<StatementLine>> GetStatementAsync(Guid accountId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

public interface IIdempotencyStore
{
    Task<IdempotencyRecord?> FindAsync(string ownerId, string key, CancellationToken ct);

    void Add(IdempotencyRecord record);
}

public interface IProfitDistributionRuns
{
    Task<bool> ExistsAsync(Currency currency, DateTimeOffset periodStart, DateTimeOffset periodEnd, CancellationToken ct);

    void Add(ProfitDistributionRun run);
}

/// <summary>Transactional outbox: messages are stored with the business change and published later.</summary>
public interface IOutbox
{
    void Enqueue(IIntegrationEvent @event);
}

public interface IUnitOfWork
{
    /// <summary>Commits all pending changes in one transaction.</summary>
    /// <exception cref="ConcurrencyConflictException">An account was changed concurrently.</exception>
    /// <exception cref="DuplicateIdempotencyKeyException">Another request with the same idempotency key won the race.</exception>
    Task SaveChangesAsync(CancellationToken ct);

    /// <summary>Discards tracked changes so an operation can be retried from fresh data.</summary>
    void Reset();
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public interface IAccountNumberGenerator
{
    long Next();
}

public sealed record CurrentUser(string Id, bool IsAdmin);

public sealed class IdempotencyRecord
{
    public IdempotencyRecord(string ownerId, string key, string requestHash, Guid resultId, DateTimeOffset createdAt)
    {
        OwnerId = ownerId;
        Key = key;
        RequestHash = requestHash;
        ResultId = resultId;
        CreatedAt = createdAt;
    }

    public string OwnerId { get; private set; }

    public string Key { get; private set; }

    public string RequestHash { get; private set; }

    /// <summary>Id of the posting created by the first request.</summary>
    public Guid ResultId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}

public sealed class ProfitDistributionRun
{
    public ProfitDistributionRun(Guid id, Currency currency, DateTimeOffset periodStart, DateTimeOffset periodEnd, decimal poolProfit, decimal distributed, Guid? postingId, DateTimeOffset createdAt)
    {
        Id = id;
        Currency = currency;
        PeriodStart = periodStart;
        PeriodEnd = periodEnd;
        PoolProfit = poolProfit;
        Distributed = distributed;
        PostingId = postingId;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public Currency Currency { get; private set; }

    public DateTimeOffset PeriodStart { get; private set; }

    public DateTimeOffset PeriodEnd { get; private set; }

    public decimal PoolProfit { get; private set; }

    public decimal Distributed { get; private set; }

    public Guid? PostingId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}

public sealed record StatementLine(Guid PostingId, PostingType Type, string Description, decimal Amount, decimal BalanceAfter, DateTimeOffset BookedAt);
