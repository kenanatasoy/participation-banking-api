using ParticipationBanking.Domain;

namespace ParticipationBanking.Application;

public interface IIntegrationEvent
{
    Guid EventId { get; }

    DateTimeOffset OccurredAt { get; }

    /// <summary>Routing key used on the message broker, e.g. "banking.transfer.completed".</summary>
    string Type { get; }
}

public sealed record MoneyDeposited(Guid EventId, DateTimeOffset OccurredAt, Guid PostingId, Guid AccountId, decimal Amount, Currency Currency)
    : IIntegrationEvent
{
    public string Type => "banking.deposit.completed";
}

public sealed record TransferCompleted(Guid EventId, DateTimeOffset OccurredAt, Guid PostingId, string FromIban, string ToIban, decimal Amount, Currency Currency)
    : IIntegrationEvent
{
    public string Type => "banking.transfer.completed";
}

public sealed record ProfitDistributed(Guid EventId, DateTimeOffset OccurredAt, Guid RunId, Currency Currency, decimal PoolProfit, decimal Distributed, int Accounts)
    : IIntegrationEvent
{
    public string Type => "banking.profit.distributed";
}
