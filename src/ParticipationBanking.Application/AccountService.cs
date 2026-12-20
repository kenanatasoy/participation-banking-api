using ParticipationBanking.Domain;

namespace ParticipationBanking.Application;

public sealed class AccountService(
    IAccountRepository accounts,
    IPostingRepository postings,
    IUnitOfWork unitOfWork,
    IAccountNumberGenerator accountNumbers,
    IClock clock)
{
    public async Task<AccountDto> OpenAsync(CurrentUser user, OpenAccountRequest request, CancellationToken ct)
    {
        if (request.Type == AccountType.System || !Enum.IsDefined(request.Type))
        {
            throw RequestValidationException.For(nameof(request.Type), "Type must be Current or Participation.");
        }

        if (!Enum.IsDefined(request.Currency))
        {
            throw RequestValidationException.For(nameof(request.Currency), "Currency must be TRY, USD or EUR.");
        }

        var account = Account.OpenCustomerAccount(user.Id, request.Type, request.Currency, accountNumbers.Next(), clock.UtcNow);
        accounts.Add(account);
        await unitOfWork.SaveChangesAsync(ct);
        return AccountDto.From(account);
    }

    public async Task<AccountDto> GetAsync(CurrentUser user, Guid accountId, CancellationToken ct)
    {
        var account = await LoadOwnedAsync(user, accountId, ct);
        return AccountDto.From(account);
    }

    public async Task<IReadOnlyList<AccountDto>> ListMineAsync(CurrentUser user, CancellationToken ct)
    {
        var mine = await accounts.ListByOwnerAsync(user.Id, ct);
        return mine.Select(AccountDto.From).ToList();
    }

    public async Task<StatementDto> GetStatementAsync(CurrentUser user, Guid accountId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var account = await LoadOwnedAsync(user, accountId, ct);
        // Timestamps are stored as UTC (timestamptz); normalise whatever offset the client sent.
        var end = (to ?? clock.UtcNow).ToUniversalTime();
        var start = (from ?? end.AddDays(-30)).ToUniversalTime();
        if (start >= end)
        {
            throw RequestValidationException.For("from", "'from' must be before 'to'.");
        }

        if ((end - start).TotalDays > 366)
        {
            throw RequestValidationException.For("from", "A statement can cover at most one year.");
        }

        var lines = await postings.GetStatementAsync(account.Id, start, end, ct);
        var closing = lines.Count > 0 ? lines[^1].BalanceAfter : await OpeningBalanceAsync(account, end, ct);
        return new StatementDto(account.Id, account.Iban, start, end, closing, lines);
    }

    private async Task<decimal> OpeningBalanceAsync(Account account, DateTimeOffset at, CancellationToken ct)
    {
        var after = await postings.GetLinesSinceAsync([account.Id], at, ct);
        return account.Balance - after.Sum(l => l.Amount);
    }

    private async Task<Account> LoadOwnedAsync(CurrentUser user, Guid accountId, CancellationToken ct)
    {
        var account = await accounts.GetAsync(accountId, ct) ?? throw new NotFoundException($"Account {accountId} was not found.");
        if (!user.IsAdmin && account.OwnerId != user.Id)
        {
            // Do not reveal that the account exists.
            throw new NotFoundException($"Account {accountId} was not found.");
        }

        return account;
    }
}
