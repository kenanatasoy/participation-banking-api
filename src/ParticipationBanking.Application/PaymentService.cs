using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ParticipationBanking.Domain;

namespace ParticipationBanking.Application;

/// <summary>
/// Deposits and transfers.
///
/// Guarantees:
/// * Double-entry: every movement is a balanced <see cref="Posting"/>.
/// * No lost updates / overdrafts under concurrency: accounts carry an optimistic concurrency token;
///   on conflict the whole operation is retried on fresh data.
/// * Exactly-once from the client's point of view: the Idempotency-Key and the posting are committed
///   in the same transaction, so a retried request returns the original result instead of paying twice.
/// * Reliable events: integration events go to the outbox in that same transaction.
/// </summary>
public sealed class PaymentService(
    IAccountRepository accounts,
    IPostingRepository postings,
    IIdempotencyStore idempotency,
    IOutbox outbox,
    IUnitOfWork unitOfWork,
    IClock clock)
{
    internal const int MaxAttempts = 5;

    public Task<PostingResult> DepositAsync(CurrentUser user, Guid accountId, DepositRequest request, string? idempotencyKey, CancellationToken ct)
    {
        if (!user.IsAdmin)
        {
            throw new ForbiddenException("Only bank staff can book cash deposits.");
        }

        var amount = ValidateAmount(request.Amount);
        var description = Describe(request.Description, "Cash deposit");
        var hash = Hash("deposit", accountId.ToString(), amount.ToString(CultureInfo.InvariantCulture), description);

        return ExecuteIdempotentAsync(user, idempotencyKey, hash, async () =>
        {
            var account = await accounts.GetAsync(accountId, ct) ?? throw new NotFoundException($"Account {accountId} was not found.");
            if (account.IsSystem)
            {
                throw RequestValidationException.For(nameof(accountId), "Deposits go to customer accounts only.");
            }

            var cash = await accounts.GetSystemAccountAsync(SystemAccountKind.CashSettlement, account.Currency, ct);
            var now = clock.UtcNow;
            var posting = Posting.Book(PostingType.Deposit, description, now, [(cash, -amount), (account, amount)]);
            postings.Add(posting);
            outbox.Enqueue(new MoneyDeposited(Guid.NewGuid(), now, posting.Id, account.Id, amount, account.Currency));
            return posting;
        }, ct);
    }

    public Task<PostingResult> TransferAsync(CurrentUser user, TransferRequest request, string? idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw RequestValidationException.For("Idempotency-Key", "The Idempotency-Key header is required for transfers.");
        }

        var amount = ValidateAmount(request.Amount);
        var toIban = (request.ToIban ?? string.Empty).Replace(" ", string.Empty).ToUpperInvariant();
        if (!Iban.IsValid(toIban))
        {
            throw RequestValidationException.For(nameof(request.ToIban), "Not a valid Turkish IBAN.");
        }

        var description = Describe(request.Description, "Transfer");
        var hash = Hash("transfer", request.FromAccountId.ToString(), toIban, amount.ToString(CultureInfo.InvariantCulture), description);

        return ExecuteIdempotentAsync(user, idempotencyKey, hash, async () =>
        {
            var from = await accounts.GetAsync(request.FromAccountId, ct);
            if (from is null || (from.OwnerId != user.Id && !user.IsAdmin))
            {
                throw new NotFoundException($"Account {request.FromAccountId} was not found.");
            }

            if (from.IsSystem)
            {
                throw new ForbiddenException("Transfers from system accounts are not allowed.");
            }

            var to = await accounts.GetByIbanAsync(toIban, ct) ?? throw new NotFoundException($"No account with IBAN {toIban}.");
            if (to.Id == from.Id)
            {
                throw RequestValidationException.For(nameof(request.ToIban), "Source and destination must differ.");
            }

            if (to.IsSystem)
            {
                throw new ForbiddenException("Transfers to system accounts are not allowed.");
            }

            var now = clock.UtcNow;
            var posting = Posting.Book(PostingType.Transfer, description, now, [(from, -amount), (to, amount)]);
            postings.Add(posting);
            outbox.Enqueue(new TransferCompleted(Guid.NewGuid(), now, posting.Id, from.Iban, to.Iban, amount, from.Currency));
            return posting;
        }, ct);
    }

    private async Task<PostingResult> ExecuteIdempotentAsync(CurrentUser user, string? key, string requestHash, Func<Task<Posting>> operation, CancellationToken ct)
    {
        if (key is not null && (key.Length is < 8 or > 100))
        {
            throw RequestValidationException.For("Idempotency-Key", "Idempotency-Key must be 8-100 characters.");
        }

        for (var attempt = 1; ; attempt++)
        {
            if (key is not null)
            {
                var existing = await idempotency.FindAsync(user.Id, key, ct);
                if (existing is not null)
                {
                    return await ReplayAsync(existing, requestHash, ct);
                }
            }

            try
            {
                var posting = await operation();
                if (key is not null)
                {
                    idempotency.Add(new IdempotencyRecord(user.Id, key, requestHash, posting.Id, clock.UtcNow));
                }

                await unitOfWork.SaveChangesAsync(ct);
                return ToResult(posting, replayed: false);
            }
            catch (ConcurrencyConflictException) when (attempt < MaxAttempts)
            {
                unitOfWork.Reset();
                await Task.Delay(Random.Shared.Next(5, 25 * attempt), ct);
            }
            catch (ConcurrencyConflictException)
            {
                unitOfWork.Reset();
                throw new TooMuchContentionException();
            }
            catch (DuplicateIdempotencyKeyException)
            {
                // A parallel request with the same key committed first: loop and replay its result.
                unitOfWork.Reset();
            }
            catch
            {
                unitOfWork.Reset();
                throw;
            }
        }
    }

    private async Task<PostingResult> ReplayAsync(IdempotencyRecord existing, string requestHash, CancellationToken ct)
    {
        if (existing.RequestHash != requestHash)
        {
            throw new IdempotencyKeyReusedException();
        }

        var original = await postings.GetAsync(existing.ResultId, ct)
            ?? throw new InvalidOperationException($"Posting {existing.ResultId} referenced by an idempotency record is missing.");
        return ToResult(original, replayed: true);
    }

    private static PostingResult ToResult(Posting posting, bool replayed) =>
        new(posting.Id, posting.Type, posting.Lines.Where(l => l.Amount > 0).Sum(l => l.Amount), posting.Currency, posting.BookedAt, replayed);

    private static decimal ValidateAmount(decimal amount)
    {
        try
        {
            return Money.EnsureValidAmount(amount);
        }
        catch (DomainException ex)
        {
            throw RequestValidationException.For("Amount", ex.Message);
        }
    }

    private static string Describe(string? description, string fallback)
    {
        var value = string.IsNullOrWhiteSpace(description) ? fallback : description.Trim();
        if (value.Length > 140)
        {
            throw RequestValidationException.For("Description", "Description can be at most 140 characters.");
        }

        return value;
    }

    private static string Hash(params string[] parts)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', parts)));
        return Convert.ToHexString(bytes);
    }
}
