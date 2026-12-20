namespace ParticipationBanking.Domain;

/// <summary>A business rule was violated. Mapped to HTTP 422 by the API.</summary>
public class DomainException : Exception
{
    public DomainException(string code, string message) : base(message) => Code = code;

    /// <summary>Stable, machine-readable error code (e.g. "insufficient_funds").</summary>
    public string Code { get; }
}
