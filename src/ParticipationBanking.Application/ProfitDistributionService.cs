using ParticipationBanking.Domain;

namespace ParticipationBanking.Application;

/// <summary>
/// Distributes a pool's profit for a closed period to participation (katılma) accounts,
/// weighted by balance-days. One posting debits the profit pool and credits every eligible account.
/// A period can be distributed only once per currency.
/// </summary>
public sealed class ProfitDistributionService(
    IAccountRepository accounts,
    IPostingRepository postings,
    IProfitDistributionRuns runs,
    IOutbox outbox,
    IUnitOfWork unitOfWork,
    IClock clock)
{
    public async Task<ProfitDistributionResult> DistributeAsync(CurrentUser user, ProfitDistributionRequest request, CancellationToken ct)
    {
        if (!user.IsAdmin)
        {
            throw new ForbiddenException("Only bank staff can distribute profit.");
        }

        request = request with
        {
            PeriodStart = request.PeriodStart.ToUniversalTime(),
            PeriodEnd = request.PeriodEnd.ToUniversalTime(),
        };

        var now = clock.UtcNow;
        if (request.PeriodEnd > now)
        {
            throw RequestValidationException.For(nameof(request.PeriodEnd), "The period must be closed (end in the past).");
        }

        if (await runs.ExistsAsync(request.Currency, request.PeriodStart, request.PeriodEnd, ct))
        {
            throw new DomainException("already_distributed", "Profit for this period and currency was already distributed.");
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await DistributeOnceAsync(request, now, ct);
            }
            catch (ConcurrencyConflictException) when (attempt < PaymentService.MaxAttempts)
            {
                unitOfWork.Reset();
            }
            catch
            {
                unitOfWork.Reset();
                throw;
            }
        }
    }

    private async Task<ProfitDistributionResult> DistributeOnceAsync(ProfitDistributionRequest request, DateTimeOffset now, CancellationToken ct)
    {
        var participants = await accounts.ListActiveParticipationAccountsAsync(request.Currency, ct);
        var ids = participants.Select(a => a.Id).ToList();
        var lines = await postings.GetLinesSinceAsync(ids, request.PeriodStart, ct);
        var byAccount = lines.ToLookup(l => l.AccountId);

        var histories = participants.Select(a =>
        {
            var since = byAccount[a.Id].ToList();
            var opening = a.Balance - since.Sum(l => l.Amount);
            var movements = since
                .Where(l => l.BookedAt < request.PeriodEnd)
                .Select(l => new BalanceMovement(l.BookedAt, l.Amount))
                .ToList();
            return new ParticipantHistory(a.Id, opening, movements);
        }).ToList();

        var shares = ProfitDistributionCalculator.Calculate(
            request.PoolProfit, request.CustomerShareRatio, request.PeriodStart, request.PeriodEnd, histories);

        var distributed = shares.Sum(s => s.Amount);
        var runId = Guid.NewGuid();
        Guid? postingId = null;

        if (shares.Count > 0)
        {
            var pool = await accounts.GetSystemAccountAsync(SystemAccountKind.ProfitPool, request.Currency, ct);
            var byId = participants.ToDictionary(a => a.Id);
            var legs = new List<(Account, decimal)> { (pool, -distributed) };
            legs.AddRange(shares.Select(s => (byId[s.AccountId], s.Amount)));

            var description = $"Profit share {request.PeriodStart:yyyy-MM-dd}..{request.PeriodEnd:yyyy-MM-dd}";
            var posting = Posting.Book(PostingType.ProfitShare, description, now, legs);
            postings.Add(posting);
            postingId = posting.Id;
        }

        runs.Add(new ProfitDistributionRun(runId, request.Currency, request.PeriodStart, request.PeriodEnd, request.PoolProfit, distributed, postingId, now));
        outbox.Enqueue(new ProfitDistributed(Guid.NewGuid(), now, runId, request.Currency, request.PoolProfit, distributed, shares.Count));
        await unitOfWork.SaveChangesAsync(ct);

        return new ProfitDistributionResult(
            runId,
            request.Currency,
            request.PoolProfit,
            request.CustomerShareRatio,
            distributed,
            request.PoolProfit - distributed,
            shares);
    }
}
