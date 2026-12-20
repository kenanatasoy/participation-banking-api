using ParticipationBanking.Application;
using ParticipationBanking.Domain;

namespace ParticipationBanking.UnitTests.Fakes;

/// <summary>
/// In-memory implementation of the application ports. It snapshots committed state so that
/// <see cref="Reset"/> behaves like discarding an EF Core change tracker.
/// </summary>
public sealed class InMemoryBank : IAccountRepository, IPostingRepository, IIdempotencyStore, IProfitDistributionRuns, IOutbox, IUnitOfWork, IClock, IAccountNumberGenerator
{
    private readonly Dictionary<Guid, Account> _accounts = new();
    private readonly List<Posting> _postings = new();
    private readonly List<IdempotencyRecord> _idempotency = new();
    private readonly List<ProfitDistributionRun> _runs = new();
    private readonly List<object> _pending = new();
    private long _nextNumber = 1_000_000;

    public InMemoryBank(DateTimeOffset now)
    {
        UtcNow = now;
        foreach (var currency in Enum.GetValues<Currency>())
        {
            _accounts.Add(Guid.NewGuid(), Account.OpenSystemAccount(SystemAccountKind.CashSettlement, currency, Next(), now));
            _accounts.Add(Guid.NewGuid(), Account.OpenSystemAccount(SystemAccountKind.ProfitPool, currency, Next(), now));
        }

        // Re-key by the account's own id.
        var all = _accounts.Values.ToList();
        _accounts.Clear();
        all.ForEach(a => _accounts[a.Id] = a);
    }

    public DateTimeOffset UtcNow { get; set; }

    public List<IIntegrationEvent> PublishedEvents { get; } = new();

    public List<IIntegrationEvent> PendingEvents { get; } = new();

    public int SaveCalls { get; private set; }

    /// <summary>Number of upcoming SaveChanges calls that should fail with a concurrency conflict.</summary>
    public int FailNextSavesWithConflict { get; set; }

    public IReadOnlyList<Posting> Postings => _postings;

    public long Next() => _nextNumber++;

    // IAccountRepository
    public Task<Account?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(_accounts.GetValueOrDefault(id));

    public Task<Account?> GetByIbanAsync(string iban, CancellationToken ct) =>
        Task.FromResult(_accounts.Values.FirstOrDefault(a => a.Iban == iban));

    public Task<Account> GetSystemAccountAsync(SystemAccountKind kind, Currency currency, CancellationToken ct) =>
        Task.FromResult(_accounts.Values.Single(a => a.SystemKind == kind && a.Currency == currency));

    public Task<IReadOnlyList<Account>> ListByOwnerAsync(string ownerId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Account>>(_accounts.Values.Where(a => a.OwnerId == ownerId).ToList());

    public Task<IReadOnlyList<Account>> ListActiveParticipationAccountsAsync(Currency currency, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Account>>(_accounts.Values
            .Where(a => a.Type == AccountType.Participation && a.Currency == currency && a.Status == AccountStatus.Active)
            .ToList());

    public void Add(Account account) => _pending.Add(account);

    // IPostingRepository
    public void Add(Posting posting) => _pending.Add(posting);

    Task<Posting?> IPostingRepository.GetAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_postings.FirstOrDefault(p => p.Id == id));

    public Task<IReadOnlyList<PostingLine>> GetLinesSinceAsync(IReadOnlyCollection<Guid> accountIds, DateTimeOffset from, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PostingLine>>(_postings
            .SelectMany(p => p.Lines)
            .Where(l => accountIds.Contains(l.AccountId) && l.BookedAt >= from)
            .OrderBy(l => l.BookedAt)
            .ToList());

    public Task<IReadOnlyList<StatementLine>> GetStatementAsync(Guid accountId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StatementLine>>(_postings
            .SelectMany(p => p.Lines.Select(l => (p, l)))
            .Where(x => x.l.AccountId == accountId && x.l.BookedAt >= from && x.l.BookedAt < to)
            .OrderBy(x => x.l.BookedAt)
            .Select(x => new StatementLine(x.p.Id, x.p.Type, x.p.Description, x.l.Amount, x.l.BalanceAfter, x.l.BookedAt))
            .ToList());

    // IIdempotencyStore
    public Task<IdempotencyRecord?> FindAsync(string ownerId, string key, CancellationToken ct) =>
        Task.FromResult(_idempotency.FirstOrDefault(r => r.OwnerId == ownerId && r.Key == key));

    public void Add(IdempotencyRecord record) => _pending.Add(record);

    // IProfitDistributionRuns
    public Task<bool> ExistsAsync(Currency currency, DateTimeOffset periodStart, DateTimeOffset periodEnd, CancellationToken ct) =>
        Task.FromResult(_runs.Any(r => r.Currency == currency && r.PeriodStart == periodStart && r.PeriodEnd == periodEnd));

    public void Add(ProfitDistributionRun run) => _pending.Add(run);

    // IOutbox
    public void Enqueue(IIntegrationEvent @event) => PendingEvents.Add(@event);

    // IUnitOfWork
    public Task SaveChangesAsync(CancellationToken ct)
    {
        SaveCalls++;
        if (FailNextSavesWithConflict > 0)
        {
            FailNextSavesWithConflict--;
            throw new ConcurrencyConflictException(new InvalidOperationException("simulated"));
        }

        foreach (var item in _pending)
        {
            switch (item)
            {
                case Account a: _accounts[a.Id] = a; break;
                case Posting p: _postings.Add(p); break;
                case IdempotencyRecord r: _idempotency.Add(r); break;
                case ProfitDistributionRun run: _runs.Add(run); break;
            }
        }

        _pending.Clear();
        PublishedEvents.AddRange(PendingEvents);
        PendingEvents.Clear();
        Snapshot();
        return Task.CompletedTask;
    }

    public void Reset()
    {
        _pending.Clear();
        PendingEvents.Clear();
        Restore();
    }

    // Balance snapshots emulate "reload from the database" after a rollback.
    private Dictionary<Guid, decimal> _committedBalances = new();

    private void Snapshot() => _committedBalances = _accounts.Values.ToDictionary(a => a.Id, a => a.Balance);

    private void Restore()
    {
        foreach (var account in _accounts.Values)
        {
            var committed = _committedBalances.GetValueOrDefault(account.Id);
            var diff = committed - account.Balance;
            if (diff != 0)
            {
                typeof(Account).GetProperty(nameof(Account.Balance))!.SetValue(account, committed);
            }
        }
    }
}
