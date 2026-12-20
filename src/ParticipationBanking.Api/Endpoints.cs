using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using ParticipationBanking.Application;

namespace ParticipationBanking.Api;

internal static class Endpoints
{
    public const string StaffPolicy = "staff";

    public static void MapBankingEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/v1").RequireAuthorization();

        var accounts = api.MapGroup("/accounts").WithTags("Accounts");

        accounts.MapPost("", async (OpenAccountRequest request, ClaimsPrincipal principal, AccountService service, CancellationToken ct) =>
            {
                var account = await service.OpenAsync(principal.ToCurrentUser(), request, ct);
                return Results.Created($"/api/v1/accounts/{account.Id}", account);
            })
            .WithSummary("Open a current (cari) or participation (katılma) account")
            .Produces<AccountDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem();

        accounts.MapGet("", async (ClaimsPrincipal principal, AccountService service, CancellationToken ct) =>
                Results.Ok(await service.ListMineAsync(principal.ToCurrentUser(), ct)))
            .WithSummary("List my accounts")
            .Produces<IReadOnlyList<AccountDto>>();

        accounts.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal principal, AccountService service, CancellationToken ct) =>
                Results.Ok(await service.GetAsync(principal.ToCurrentUser(), id, ct)))
            .WithSummary("Get an account")
            .Produces<AccountDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        accounts.MapGet("/{id:guid}/statement", async (Guid id, DateTimeOffset? from, DateTimeOffset? to, ClaimsPrincipal principal, AccountService service, CancellationToken ct) =>
                Results.Ok(await service.GetStatementAsync(principal.ToCurrentUser(), id, from, to, ct)))
            .WithSummary("Account statement with running balance (default: last 30 days)")
            .Produces<StatementDto>();

        accounts.MapPost("/{id:guid}/deposits", async (
                Guid id,
                DepositRequest request,
                [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
                ClaimsPrincipal principal,
                PaymentService service,
                HttpResponse response,
                CancellationToken ct) =>
            {
                var result = await service.DepositAsync(principal.ToCurrentUser(), id, request, idempotencyKey, ct);
                return ToHttp(result, response);
            })
            .RequireAuthorization(StaffPolicy)
            .WithSummary("Book a cash deposit (bank staff only)")
            .Produces<PostingResult>(StatusCodes.Status201Created);

        api.MapPost("/transfers", async (
                TransferRequest request,
                [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
                ClaimsPrincipal principal,
                PaymentService service,
                HttpResponse response,
                CancellationToken ct) =>
            {
                var result = await service.TransferAsync(principal.ToCurrentUser(), request, idempotencyKey, ct);
                return ToHttp(result, response);
            })
            .WithTags("Transfers")
            .WithSummary("Transfer money to an IBAN. Requires an Idempotency-Key header; retries with the same key return the original result.")
            .Produces<PostingResult>(StatusCodes.Status201Created)
            .Produces<PostingResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        api.MapPost("/admin/profit-distributions", async (ProfitDistributionRequest request, ClaimsPrincipal principal, ProfitDistributionService service, CancellationToken ct) =>
            {
                var result = await service.DistributeAsync(principal.ToCurrentUser(), request, ct);
                return Results.Created($"/api/v1/admin/profit-distributions/{result.RunId}", result);
            })
            .RequireAuthorization(StaffPolicy)
            .WithTags("Admin")
            .WithSummary("Distribute a closed period's pool profit to participation accounts (kâr payı dağıtımı)")
            .Produces<ProfitDistributionResult>(StatusCodes.Status201Created);
    }

    private static IResult ToHttp(PostingResult result, HttpResponse response)
    {
        if (result.Replayed)
        {
            response.Headers["Idempotent-Replayed"] = "true";
            return Results.Ok(result);
        }

        return Results.Created($"/api/v1/postings/{result.PostingId}", result);
    }

    public static CurrentUser ToCurrentUser(this ClaimsPrincipal principal)
    {
        var id = principal.FindFirst("sub")?.Value ?? throw new ForbiddenException("Token has no subject.");
        return new CurrentUser(id, principal.IsInRole("staff"));
    }
}
