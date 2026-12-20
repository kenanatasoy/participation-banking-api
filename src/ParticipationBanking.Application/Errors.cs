namespace ParticipationBanking.Application;

public sealed class NotFoundException(string message) : Exception(message);

public sealed class ForbiddenException(string message) : Exception(message);

public sealed class RequestValidationException(IDictionary<string, string[]> errors)
    : Exception("One or more validation errors occurred.")
{
    public IDictionary<string, string[]> Errors { get; } = errors;

    public static RequestValidationException For(string field, string message) =>
        new(new Dictionary<string, string[]> { [field] = [message] });
}

/// <summary>The same idempotency key was reused with a different request body.</summary>
public sealed class IdempotencyKeyReusedException() : Exception("The Idempotency-Key was already used with a different request.");

public sealed class ConcurrencyConflictException(Exception inner) : Exception("The resource was modified concurrently.", inner);

public sealed class DuplicateIdempotencyKeyException(Exception inner) : Exception("Duplicate idempotency key.", inner);

/// <summary>Raised when an operation keeps losing optimistic-concurrency races; mapped to HTTP 409 so clients can retry.</summary>
public sealed class TooMuchContentionException() : Exception("The account is busy, please retry.");
