using ParticipationBanking.Application;
using ParticipationBanking.Domain;
using ParticipationBanking.UnitTests.Fakes;
using Xunit;

namespace ParticipationBanking.UnitTests;

public class PaymentServiceTests
{
    private static readonly CurrentUser Alice = new("alice", IsAdmin: false);
    private static readonly CurrentUser Bob = new("bob", IsAdmin: false);
    private static readonly CurrentUser Teller = new("teller-1", IsAdmin: true);

    private readonly InMemoryBank _bank = new(new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly AccountService _accounts;
    private readonly PaymentService _payments;

    public PaymentServiceTests()
    {
        _accounts = new AccountService(_bank, _bank, _bank, _bank, _bank);
        _payments = new PaymentService(_bank, _bank, _bank, _bank, _bank, _bank);
    }

    private async Task<AccountDto> OpenFunded(CurrentUser owner, decimal amount)
    {
        var account = await _accounts.OpenAsync(owner, new OpenAccountRequest(AccountType.Current, Currency.TRY), CancellationToken.None);
        if (amount > 0)
        {
            await _payments.DepositAsync(Teller, account.Id, new DepositRequest(amount, null), null, CancellationToken.None);
        }

        return account;
    }

    [Fact]
    public async Task Transfer_moves_money_and_emits_one_event()
    {
        var from = await OpenFunded(Alice, 100m);
        var to = await OpenFunded(Bob, 0m);

        var result = await _payments.TransferAsync(Alice, new TransferRequest(from.Id, to.Iban, 40m, "rent"), "key-00000001", CancellationToken.None);

        Assert.False(result.Replayed);
        Assert.Equal(40m, result.Amount);
        Assert.Equal(60m, (await _accounts.GetAsync(Alice, from.Id, CancellationToken.None)).Balance);
        Assert.Equal(40m, (await _accounts.GetAsync(Bob, to.Id, CancellationToken.None)).Balance);
        Assert.Single(_bank.PublishedEvents.OfType<TransferCompleted>());
    }

    [Fact]
    public async Task Same_idempotency_key_replays_instead_of_paying_twice()
    {
        var from = await OpenFunded(Alice, 100m);
        var to = await OpenFunded(Bob, 0m);
        var request = new TransferRequest(from.Id, to.Iban, 30m, null);

        var first = await _payments.TransferAsync(Alice, request, "key-00000002", CancellationToken.None);
        var second = await _payments.TransferAsync(Alice, request, "key-00000002", CancellationToken.None);

        Assert.Equal(first.PostingId, second.PostingId);
        Assert.True(second.Replayed);
        Assert.Equal(70m, (await _accounts.GetAsync(Alice, from.Id, CancellationToken.None)).Balance);
        Assert.Single(_bank.PublishedEvents.OfType<TransferCompleted>());
    }

    [Fact]
    public async Task Reusing_a_key_with_a_different_body_is_rejected()
    {
        var from = await OpenFunded(Alice, 100m);
        var to = await OpenFunded(Bob, 0m);

        await _payments.TransferAsync(Alice, new TransferRequest(from.Id, to.Iban, 30m, null), "key-00000003", CancellationToken.None);

        await Assert.ThrowsAsync<IdempotencyKeyReusedException>(() =>
            _payments.TransferAsync(Alice, new TransferRequest(from.Id, to.Iban, 31m, null), "key-00000003", CancellationToken.None));
    }

    [Fact]
    public async Task Cannot_spend_from_someone_elses_account()
    {
        var bobs = await OpenFunded(Bob, 100m);
        var alices = await OpenFunded(Alice, 0m);

        await Assert.ThrowsAsync<NotFoundException>(() =>
            _payments.TransferAsync(Alice, new TransferRequest(bobs.Id, alices.Iban, 10m, null), "key-00000004", CancellationToken.None));
    }

    [Fact]
    public async Task Insufficient_funds_leaves_balances_unchanged()
    {
        var from = await OpenFunded(Alice, 10m);
        var to = await OpenFunded(Bob, 0m);

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            _payments.TransferAsync(Alice, new TransferRequest(from.Id, to.Iban, 10.01m, null), "key-00000005", CancellationToken.None));

        Assert.Equal("insufficient_funds", ex.Code);
        Assert.Equal(10m, (await _accounts.GetAsync(Alice, from.Id, CancellationToken.None)).Balance);
    }

    [Fact]
    public async Task Concurrency_conflicts_are_retried_on_fresh_data()
    {
        var from = await OpenFunded(Alice, 100m);
        var to = await OpenFunded(Bob, 0m);
        _bank.FailNextSavesWithConflict = 2;

        var result = await _payments.TransferAsync(Alice, new TransferRequest(from.Id, to.Iban, 25m, null), "key-00000006", CancellationToken.None);

        Assert.False(result.Replayed);
        Assert.Equal(75m, (await _accounts.GetAsync(Alice, from.Id, CancellationToken.None)).Balance);
        Assert.Equal(25m, (await _accounts.GetAsync(Bob, to.Id, CancellationToken.None)).Balance);
        Assert.Single(_bank.PublishedEvents.OfType<TransferCompleted>());
    }

    [Fact]
    public async Task Persistent_contention_surfaces_as_retryable_error()
    {
        var from = await OpenFunded(Alice, 100m);
        var to = await OpenFunded(Bob, 0m);
        _bank.FailNextSavesWithConflict = PaymentService.MaxAttempts;

        await Assert.ThrowsAsync<TooMuchContentionException>(() =>
            _payments.TransferAsync(Alice, new TransferRequest(from.Id, to.Iban, 25m, null), "key-00000007", CancellationToken.None));
        Assert.Equal(100m, (await _accounts.GetAsync(Alice, from.Id, CancellationToken.None)).Balance);
    }

    [Fact]
    public async Task Transfers_require_an_idempotency_key()
    {
        var from = await OpenFunded(Alice, 100m);
        var to = await OpenFunded(Bob, 0m);

        await Assert.ThrowsAsync<RequestValidationException>(() =>
            _payments.TransferAsync(Alice, new TransferRequest(from.Id, to.Iban, 1m, null), null, CancellationToken.None));
    }

    [Fact]
    public async Task Only_staff_can_deposit_cash()
    {
        var account = await OpenFunded(Alice, 0m);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _payments.DepositAsync(Alice, account.Id, new DepositRequest(1_000_000m, null), null, CancellationToken.None));
    }

    [Fact]
    public async Task Ledger_stays_balanced_across_operations()
    {
        var a = await OpenFunded(Alice, 500m);
        var b = await OpenFunded(Bob, 250m);
        await _payments.TransferAsync(Alice, new TransferRequest(a.Id, b.Iban, 123.45m, null), "key-00000008", CancellationToken.None);
        await _payments.TransferAsync(Bob, new TransferRequest(b.Id, a.Iban, 0.05m, null), "key-00000009", CancellationToken.None);

        Assert.True(_bank.Postings.All(p => p.Lines.Sum(l => l.Amount) == 0));
        Assert.Equal(0m, _bank.Postings.SelectMany(p => p.Lines).Sum(l => l.Amount));
    }
}

public class ProfitDistributionServiceTests
{
    private static readonly CurrentUser Admin = new("ops", IsAdmin: true);
    private static readonly DateTimeOffset PeriodStart = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Distributes_to_participation_accounts_only_and_once_per_period()
    {
        var bank = new InMemoryBank(PeriodStart);
        var accounts = new AccountService(bank, bank, bank, bank, bank);
        var payments = new PaymentService(bank, bank, bank, bank, bank, bank);
        var service = new ProfitDistributionService(bank, bank, bank, bank, bank, bank);

        var saver = await accounts.OpenAsync(new CurrentUser("alice", false), new OpenAccountRequest(AccountType.Participation, Currency.TRY), CancellationToken.None);
        var late = await accounts.OpenAsync(new CurrentUser("bob", false), new OpenAccountRequest(AccountType.Participation, Currency.TRY), CancellationToken.None);
        var current = await accounts.OpenAsync(new CurrentUser("carol", false), new OpenAccountRequest(AccountType.Current, Currency.TRY), CancellationToken.None);

        await payments.DepositAsync(Admin, saver.Id, new DepositRequest(10_000m, null), null, CancellationToken.None);
        await payments.DepositAsync(Admin, current.Id, new DepositRequest(10_000m, null), null, CancellationToken.None);
        bank.UtcNow = PeriodStart.AddDays(15);
        await payments.DepositAsync(Admin, late.Id, new DepositRequest(10_000m, null), null, CancellationToken.None);
        bank.UtcNow = PeriodStart.AddDays(31);

        var request = new ProfitDistributionRequest(Currency.TRY, 1_500m, 0.8m, PeriodStart, PeriodStart.AddDays(30));
        var result = await service.DistributeAsync(Admin, request, CancellationToken.None);

        Assert.Equal(1_200m, result.Distributed);
        Assert.Equal(300m, result.BankShare);
        Assert.Equal(800m, result.Shares.Single(s => s.AccountId == saver.Id).Amount);
        Assert.Equal(400m, result.Shares.Single(s => s.AccountId == late.Id).Amount);
        Assert.DoesNotContain(result.Shares, s => s.AccountId == current.Id);

        var ex = await Assert.ThrowsAsync<DomainException>(() => service.DistributeAsync(Admin, request, CancellationToken.None));
        Assert.Equal("already_distributed", ex.Code);
    }

    [Fact]
    public async Task Customers_cannot_trigger_distribution()
    {
        var bank = new InMemoryBank(PeriodStart.AddDays(40));
        var service = new ProfitDistributionService(bank, bank, bank, bank, bank, bank);

        await Assert.ThrowsAsync<ForbiddenException>(() => service.DistributeAsync(
            new CurrentUser("alice", false),
            new ProfitDistributionRequest(Currency.TRY, 100m, 0.8m, PeriodStart, PeriodStart.AddDays(30)),
            CancellationToken.None));
    }
}
