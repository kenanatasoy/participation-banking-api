using ParticipationBanking.Domain;

namespace ParticipationBanking.Application;

public sealed record OpenAccountRequest(AccountType Type, Currency Currency);

public sealed record AccountDto(Guid Id, string Iban, string OwnerId, AccountType Type, Currency Currency, decimal Balance, AccountStatus Status, DateTimeOffset OpenedAt)
{
    public static AccountDto From(Account a) => new(a.Id, a.Iban, a.OwnerId, a.Type, a.Currency, a.Balance, a.Status, a.OpenedAt);
}

public sealed record DepositRequest(decimal Amount, string? Description);

public sealed record TransferRequest(Guid FromAccountId, string ToIban, decimal Amount, string? Description);

public sealed record PostingResult(Guid PostingId, PostingType Type, decimal Amount, Currency Currency, DateTimeOffset BookedAt, bool Replayed);

public sealed record StatementDto(Guid AccountId, string Iban, DateTimeOffset From, DateTimeOffset To, decimal ClosingBalance, IReadOnlyList<StatementLine> Lines);

public sealed record ProfitDistributionRequest(Currency Currency, decimal PoolProfit, decimal CustomerShareRatio, DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd);

public sealed record ProfitDistributionResult(Guid RunId, Currency Currency, decimal PoolProfit, decimal CustomerShareRatio, decimal Distributed, decimal BankShare, IReadOnlyList<ProfitShare> Shares);
