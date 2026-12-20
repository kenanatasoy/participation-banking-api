namespace ParticipationBanking.Domain;

public enum PostingType
{
    Deposit = 1,
    Transfer = 2,
    ProfitShare = 3,
}

/// <summary>
/// A balanced double-entry journal entry. Every posting has at least two lines and the signed
/// amounts of its lines always sum to zero, so money is never created or destroyed.
/// </summary>
public sealed class Posting
{
    private readonly List<PostingLine> _lines = new();

    private Posting()
    {
        // EF Core
        Description = string.Empty;
    }

    private Posting(Guid id, PostingType type, Currency currency, string description, DateTimeOffset bookedAt)
    {
        Id = id;
        Type = type;
        Currency = currency;
        Description = description;
        BookedAt = bookedAt;
    }

    public Guid Id { get; private set; }

    public PostingType Type { get; private set; }

    public Currency Currency { get; private set; }

    public string Description { get; private set; }

    public DateTimeOffset BookedAt { get; private set; }

    public IReadOnlyList<PostingLine> Lines => _lines;

    /// <summary>Creates the posting and applies every line to its account. Either all lines apply or the method throws.</summary>
    public static Posting Book(PostingType type, string description, DateTimeOffset bookedAt, IReadOnlyList<(Account Account, decimal SignedAmount)> legs)
    {
        if (legs.Count < 2)
        {
            throw new DomainException("unbalanced_posting", "A posting needs at least two lines.");
        }

        var currency = legs[0].Account.Currency;
        if (legs.Any(l => l.Account.Currency != currency))
        {
            throw new DomainException("currency_mismatch", "All accounts in a posting must use the same currency.");
        }

        if (legs.Any(l => l.SignedAmount == 0 || decimal.Round(l.SignedAmount, Money.Scale) != l.SignedAmount))
        {
            throw new DomainException("invalid_amount", "Posting lines must be non-zero with at most two fraction digits.");
        }

        if (legs.Sum(l => l.SignedAmount) != 0)
        {
            throw new DomainException("unbalanced_posting", "Posting lines must sum to zero.");
        }

        // Validate every leg before mutating any account so a failure leaves balances untouched.
        foreach (var leg in legs)
        {
            if (leg.Account.Status != AccountStatus.Active)
            {
                throw new DomainException("account_closed", $"Account {leg.Account.Iban} is closed.");
            }
        }

        foreach (var group in legs.GroupBy(l => l.Account.Id))
        {
            var account = group.First().Account;
            var net = group.Sum(l => l.SignedAmount);
            if (!account.IsSystem && account.Balance + net < 0)
            {
                throw new DomainException("insufficient_funds", $"Insufficient funds on account {account.Iban}.");
            }
        }

        var posting = new Posting(Guid.NewGuid(), type, currency, description, bookedAt);
        // Credits first, so an account that appears on both sides never dips below its final balance mid-way.
        foreach (var leg in legs.OrderByDescending(l => l.SignedAmount))
        {
            leg.Account.Apply(leg.SignedAmount);
            posting._lines.Add(new PostingLine(Guid.NewGuid(), posting.Id, leg.Account.Id, leg.SignedAmount, leg.Account.Balance, bookedAt));
        }

        return posting;
    }
}

public sealed class PostingLine
{
    private PostingLine()
    {
        // EF Core
    }

    internal PostingLine(Guid id, Guid postingId, Guid accountId, decimal amount, decimal balanceAfter, DateTimeOffset bookedAt)
    {
        Id = id;
        PostingId = postingId;
        AccountId = accountId;
        Amount = amount;
        BalanceAfter = balanceAfter;
        BookedAt = bookedAt;
    }

    public Guid Id { get; private set; }

    public Guid PostingId { get; private set; }

    public Guid AccountId { get; private set; }

    /// <summary>Signed amount: positive = credit (balance up), negative = debit (balance down).</summary>
    public decimal Amount { get; private set; }

    /// <summary>Account balance right after this line was applied (running balance for statements).</summary>
    public decimal BalanceAfter { get; private set; }

    public DateTimeOffset BookedAt { get; private set; }
}
