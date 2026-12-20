using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using ParticipationBanking.Application;
using ParticipationBanking.Domain;

namespace ParticipationBanking.Api;

/// <summary>Maps application and domain errors to RFC 7807 problem responses.</summary>
internal sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        ProblemDetails problem = exception switch
        {
            RequestValidationException e => new ValidationProblemDetails(e.Errors) { Status = 400, Title = "Validation failed" },
            BadHttpRequestException e => new ProblemDetails { Status = 400, Title = "Bad request", Detail = e.Message },
            NotFoundException e => new ProblemDetails { Status = 404, Title = "Not found", Detail = e.Message },
            ForbiddenException e => new ProblemDetails { Status = 403, Title = "Forbidden", Detail = e.Message },
            IdempotencyKeyReusedException e => Coded(422, "idempotency_key_reused", e.Message),
            DomainException e => Coded(422, e.Code, e.Message),
            TooMuchContentionException e => Coded(409, "contention", e.Message),
            _ => new ProblemDetails { Status = 500, Title = "Unexpected error" },
        };

        if (problem.Status == 500)
        {
            logger.LogError(exception, "Unhandled exception");
        }

        problem.Instance = http.Request.Path;
        problem.Extensions["traceId"] = http.TraceIdentifier;
        http.Response.StatusCode = problem.Status ?? 500;
        await http.Response.WriteAsJsonAsync(problem, problem.GetType(), options: null, contentType: "application/problem+json", cancellationToken: ct);
        return true;
    }

    private static ProblemDetails Coded(int status, string code, string detail)
    {
        var problem = new ProblemDetails { Status = status, Title = code, Detail = detail };
        problem.Extensions["code"] = code;
        return problem;
    }
}
