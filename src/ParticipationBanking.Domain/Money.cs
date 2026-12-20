namespace ParticipationBanking.Domain;

public enum Currency
{
    TRY = 1,
    USD = 2,
    EUR = 3,
}

/// <summary>
/// Monetary helpers. Amounts are stored as <see cref="decimal"/> with two fraction digits;
/// anything finer is rejected instead of silently rounded.
/// </summary>
public static class Money
{
    public const int Scale = 2;

    public static decimal EnsureValidAmount(decimal amount)
    {
        if (amount <= 0)
        {
            throw new DomainException("invalid_amount", "Amount must be greater than zero.");
        }

        if (decimal.Round(amount, Scale) != amount)
        {
            throw new DomainException("invalid_amount", $"Amount may have at most {Scale} fraction digits.");
        }

        return amount;
    }
}
