namespace ParticipationBanking.Domain;

/// <summary>Balance movement of one account, used to reconstruct its balance over a period.</summary>
public readonly record struct BalanceMovement(DateTimeOffset At, decimal Amount);

/// <summary>Input for one participation account: its balance at period start plus movements inside the period.</summary>
public sealed record ParticipantHistory(Guid AccountId, decimal OpeningBalance, IReadOnlyList<BalanceMovement> Movements);

public sealed record ProfitShare(Guid AccountId, decimal BalanceDays, decimal Amount);

/// <summary>
/// Kâr payı dağıtımı (profit-sharing) for participation accounts.
///
/// The pool's profit for a period is split between the bank (mudarib) and depositors according to the
/// customer share ratio (e.g. 0.80 = 80 % to customers). The customers' part is divided in proportion to
/// each account's balance-days (Σ balance × days held), so money that stayed longer earns more.
/// Results are rounded to kuruş with the largest-remainder method, so the shares add up to the
/// distributable amount exactly.
/// </summary>
public static class ProfitDistributionCalculator
{
    public static IReadOnlyList<ProfitShare> Calculate(
        decimal poolProfit,
        decimal customerShareRatio,
        DateTimeOffset periodStart,
        DateTimeOffset periodEnd,
        IReadOnlyList<ParticipantHistory> participants)
    {
        if (poolProfit <= 0 || decimal.Round(poolProfit, Money.Scale) != poolProfit)
        {
            throw new DomainException("invalid_amount", "Pool profit must be positive with at most two fraction digits.");
        }

        if (customerShareRatio <= 0 || customerShareRatio > 1)
        {
            throw new DomainException("invalid_ratio", "Customer share ratio must be in (0, 1].");
        }

        if (periodEnd <= periodStart)
        {
            throw new DomainException("invalid_period", "Period end must be after period start.");
        }

        var weights = participants
            .Select(p => (p.AccountId, BalanceDays: BalanceDays(p, periodStart, periodEnd)))
            .Where(w => w.BalanceDays > 0)
            .ToList();

        var totalWeight = weights.Sum(w => w.BalanceDays);
        if (totalWeight == 0)
        {
            return Array.Empty<ProfitShare>();
        }

        // Customers' part, truncated to kuruş: the bank keeps any sub-kuruş remainder of the split.
        var distributable = Math.Floor(poolProfit * customerShareRatio * 100m) / 100m;
        var distributableCents = (long)(distributable * 100m);

        var raw = weights
            .Select(w =>
            {
                var exactCents = distributableCents * (w.BalanceDays / totalWeight);
                var floorCents = (long)Math.Floor(exactCents);
                return (w.AccountId, w.BalanceDays, FloorCents: floorCents, Remainder: exactCents - floorCents);
            })
            .ToList();

        var leftover = distributableCents - raw.Sum(r => r.FloorCents);
        var bonus = raw
            .OrderByDescending(r => r.Remainder)
            .ThenBy(r => r.AccountId)
            .Take((int)leftover)
            .Select(r => r.AccountId)
            .ToHashSet();

        return raw
            .Select(r => new ProfitShare(
                r.AccountId,
                decimal.Round(r.BalanceDays, 4),
                (r.FloorCents + (bonus.Contains(r.AccountId) ? 1 : 0)) / 100m))
            .Where(s => s.Amount > 0)
            .ToList();
    }

    /// <summary>Σ balance × days the balance was held, measured in fractional days.</summary>
    public static decimal BalanceDays(ParticipantHistory history, DateTimeOffset periodStart, DateTimeOffset periodEnd)
    {
        var balance = history.OpeningBalance;
        var cursor = periodStart;
        decimal total = 0;

        foreach (var movement in history.Movements.Where(m => m.At >= periodStart && m.At < periodEnd).OrderBy(m => m.At))
        {
            total += balance * (decimal)(movement.At - cursor).TotalDays;
            balance += movement.Amount;
            cursor = movement.At;
        }

        total += balance * (decimal)(periodEnd - cursor).TotalDays;
        return total;
    }
}
