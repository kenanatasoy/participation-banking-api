using ParticipationBanking.Domain;
using Xunit;

namespace ParticipationBanking.UnitTests;

public class IbanTests
{
    [Fact]
    public void Created_ibans_are_valid_and_26_chars()
    {
        for (long n = 0; n < 2_000; n += 37)
        {
            var iban = Iban.Create(n * 1_234_567);
            Assert.Equal(26, iban.Length);
            Assert.True(Iban.IsValid(iban), iban);
        }
    }

    [Fact]
    public void Known_valid_iban_passes_and_single_digit_typo_fails()
    {
        // Published example of a valid Turkish IBAN.
        Assert.True(Iban.IsValid("TR33 0006 1005 1978 6457 8413 26"));
        Assert.False(Iban.IsValid("TR33 0006 1005 1978 6457 8413 27"));
        Assert.False(Iban.IsValid("DE89370400440532013000"));
        Assert.False(Iban.IsValid(null));
    }
}

public class PostingTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);

    private static Account Customer(Currency currency = Currency.TRY) =>
        Account.OpenCustomerAccount("alice", AccountType.Current, currency, Random.Shared.NextInt64(1, 9_999_999), Now);

    private static Account Cash(Currency currency = Currency.TRY) =>
        Account.OpenSystemAccount(SystemAccountKind.CashSettlement, currency, Random.Shared.NextInt64(1, 9_999_999), Now);

    [Fact]
    public void Balanced_posting_moves_money_and_records_running_balance()
    {
        var cash = Cash();
        var account = Customer();

        var posting = Posting.Book(PostingType.Deposit, "deposit", Now, [(cash, -100m), (account, 100m)]);

        Assert.Equal(100m, account.Balance);
        Assert.Equal(-100m, cash.Balance);
        Assert.Equal(0m, posting.Lines.Sum(l => l.Amount));
        Assert.Equal(100m, posting.Lines.Single(l => l.AccountId == account.Id).BalanceAfter);
    }

    [Fact]
    public void Unbalanced_posting_is_rejected()
    {
        var ex = Assert.Throws<DomainException>(() =>
            Posting.Book(PostingType.Deposit, "x", Now, [(Cash(), -100m), (Customer(), 99.99m)]));
        Assert.Equal("unbalanced_posting", ex.Code);
    }

    [Fact]
    public void Customer_account_cannot_be_overdrawn_and_nothing_changes_on_failure()
    {
        var cash = Cash();
        var a = Customer();
        var b = Customer();
        Posting.Book(PostingType.Deposit, "d", Now, [(cash, -50m), (a, 50m)]);

        var ex = Assert.Throws<DomainException>(() =>
            Posting.Book(PostingType.Transfer, "t", Now, [(a, -50.01m), (b, 50.01m)]));

        Assert.Equal("insufficient_funds", ex.Code);
        Assert.Equal(50m, a.Balance);
        Assert.Equal(0m, b.Balance);
    }

    [Fact]
    public void Currencies_cannot_be_mixed()
    {
        var ex = Assert.Throws<DomainException>(() =>
            Posting.Book(PostingType.Deposit, "x", Now, [(Cash(Currency.USD), -10m), (Customer(Currency.TRY), 10m)]));
        Assert.Equal("currency_mismatch", ex.Code);
    }

    [Fact]
    public void Sub_kurus_amounts_are_rejected()
    {
        var ex = Assert.Throws<DomainException>(() => Money.EnsureValidAmount(10.001m));
        Assert.Equal("invalid_amount", ex.Code);
    }

    [Fact]
    public void Closed_account_rejects_postings()
    {
        var cash = Cash();
        var account = Customer();
        account.Close();

        var ex = Assert.Throws<DomainException>(() =>
            Posting.Book(PostingType.Deposit, "d", Now, [(cash, -1m), (account, 1m)]));
        Assert.Equal("account_closed", ex.Code);
    }
}

public class ProfitDistributionCalculatorTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddDays(30);

    [Fact]
    public void Balance_days_account_for_when_money_arrived()
    {
        // 1 000 for the full 30 days vs. 1 000 deposited halfway (15 days).
        var full = new ParticipantHistory(Guid.NewGuid(), 1_000m, []);
        var half = new ParticipantHistory(Guid.NewGuid(), 0m, [new BalanceMovement(Start.AddDays(15), 1_000m)]);

        Assert.Equal(30_000m, ProfitDistributionCalculator.BalanceDays(full, Start, End));
        Assert.Equal(15_000m, ProfitDistributionCalculator.BalanceDays(half, Start, End));
    }

    [Fact]
    public void Customers_get_their_ratio_split_by_balance_days()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var shares = ProfitDistributionCalculator.Calculate(
            poolProfit: 900m,
            customerShareRatio: 0.8m,
            Start,
            End,
            [
                new ParticipantHistory(a, 1_000m, []),
                new ParticipantHistory(b, 0m, [new BalanceMovement(Start.AddDays(15), 1_000m)]),
            ]);

        // 720 for customers, 2:1 by balance-days.
        Assert.Equal(480m, shares.Single(s => s.AccountId == a).Amount);
        Assert.Equal(240m, shares.Single(s => s.AccountId == b).Amount);
    }

    [Fact]
    public void Rounding_never_loses_or_creates_a_kurus()
    {
        var participants = Enumerable.Range(0, 7)
            .Select(_ => new ParticipantHistory(Guid.NewGuid(), 333.33m, []))
            .ToList();

        var shares = ProfitDistributionCalculator.Calculate(100m, 0.85m, Start, End, participants);

        Assert.Equal(85m, shares.Sum(s => s.Amount));
        Assert.True(shares.Max(s => s.Amount) - shares.Min(s => s.Amount) <= 0.01m);
        Assert.True(shares.All(s => decimal.Round(s.Amount, 2) == s.Amount));
    }

    [Fact]
    public void Accounts_without_balance_get_nothing()
    {
        var shares = ProfitDistributionCalculator.Calculate(100m, 0.8m, Start, End, [new ParticipantHistory(Guid.NewGuid(), 0m, [])]);
        Assert.Empty(shares);
    }

    [Fact]
    public void Invalid_ratio_is_rejected()
    {
        var ex = Assert.Throws<DomainException>(() => ProfitDistributionCalculator.Calculate(100m, 1.5m, Start, End, []));
        Assert.Equal("invalid_ratio", ex.Code);
    }
}
