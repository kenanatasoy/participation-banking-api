namespace ParticipationBanking.Domain;

public enum AccountType
{
    /// <summary>Cari hesap: no profit share, withdrawable at any time.</summary>
    Current = 1,

    /// <summary>Katılma hesabı: profit/loss-sharing account that takes part in pool distributions.</summary>
    Participation = 2,

    /// <summary>Bank-internal account (cash settlement, profit pool). May go negative.</summary>
    System = 3,
}

public enum SystemAccountKind
{
    None = 0,
    CashSettlement = 1,
    ProfitPool = 2,
}

public enum AccountStatus
{
    Active = 1,
    Closed = 2,
}

public sealed class Account
{
    private Account()
    {
        // EF Core
        Iban = string.Empty;
        OwnerId = string.Empty;
    }

    private Account(Guid id, string iban, string ownerId, AccountType type, SystemAccountKind systemKind, Currency currency, DateTimeOffset openedAt)
    {
        Id = id;
        Iban = iban;
        OwnerId = ownerId;
        Type = type;
        SystemKind = systemKind;
        Currency = currency;
        Status = AccountStatus.Active;
        OpenedAt = openedAt;
    }

    public Guid Id { get; private set; }

    public string Iban { get; private set; }

    /// <summary>Subject id of the customer that owns the account ("bank" for system accounts).</summary>
    public string OwnerId { get; private set; }

    public AccountType Type { get; private set; }

    public SystemAccountKind SystemKind { get; private set; }

    public Currency Currency { get; private set; }

    public AccountStatus Status { get; private set; }

    /// <summary>Materialised balance. The ledger (posting lines) is the source of truth; this is kept in sync in the same DB transaction.</summary>
    public decimal Balance { get; private set; }

    public DateTimeOffset OpenedAt { get; private set; }

    /// <summary>Optimistic concurrency token (mapped to PostgreSQL xmin).</summary>
    public uint Version { get; private set; }

    public bool IsSystem => Type == AccountType.System;

    public static Account OpenCustomerAccount(string ownerId, AccountType type, Currency currency, long accountNumber, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new DomainException("invalid_owner", "Owner is required.");
        }

        if (type == AccountType.System)
        {
            throw new DomainException("invalid_account_type", "Customers cannot open system accounts.");
        }

        if (!Enum.IsDefined(currency))
        {
            throw new DomainException("invalid_currency", "Unsupported currency.");
        }

        return new Account(Guid.NewGuid(), ParticipationBanking.Domain.Iban.Create(accountNumber), ownerId, type, SystemAccountKind.None, currency, now);
    }

    public static Account OpenSystemAccount(SystemAccountKind kind, Currency currency, long accountNumber, DateTimeOffset now)
    {
        if (kind == SystemAccountKind.None)
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        return new Account(Guid.NewGuid(), ParticipationBanking.Domain.Iban.Create(accountNumber), "bank", AccountType.System, kind, currency, now);
    }

    /// <summary>Applies a signed ledger amount: positive credits (increases) the balance, negative debits it.</summary>
    internal void Apply(decimal signedAmount)
    {
        if (Status != AccountStatus.Active)
        {
            throw new DomainException("account_closed", $"Account {Iban} is closed.");
        }

        var newBalance = Balance + signedAmount;
        if (!IsSystem && newBalance < 0)
        {
            throw new DomainException("insufficient_funds", $"Insufficient funds on account {Iban}.");
        }

        Balance = newBalance;
    }

    public void Close()
    {
        if (IsSystem)
        {
            throw new DomainException("invalid_operation", "System accounts cannot be closed.");
        }

        if (Balance != 0)
        {
            throw new DomainException("balance_not_zero", "Only accounts with a zero balance can be closed.");
        }

        Status = AccountStatus.Closed;
    }
}
