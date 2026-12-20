using System.Net;
using System.Net.Http.Json;
using ParticipationBanking.Application;
using ParticipationBanking.Domain;
using Xunit;

namespace ParticipationBanking.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BankingApiTests(BankingApiFixture api)
{
    private static string NewKey() => "it-" + Guid.NewGuid().ToString("N");

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(BankingApiFixture.Json))!;

    private async Task<AccountDto> OpenAsync(HttpClient client, AccountType type = AccountType.Current, Currency currency = Currency.TRY)
    {
        var response = await client.PostAsJsonAsync("/api/v1/accounts", new { type, currency }, BankingApiFixture.Json);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Read<AccountDto>(response);
    }

    private async Task DepositAsync(Guid accountId, decimal amount)
    {
        var teller = await api.ClientForAsync("teller-" + Guid.NewGuid().ToString("N")[..6], staff: true);
        var response = await teller.PostAsJsonAsync($"/api/v1/accounts/{accountId}/deposits", new { amount }, BankingApiFixture.Json);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static Task<HttpResponseMessage> TransferAsync(HttpClient client, Guid from, string toIban, decimal amount, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfers")
        {
            Content = JsonContent.Create(new { fromAccountId = from, toIban, amount }, options: BankingApiFixture.Json),
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return client.SendAsync(request);
    }

    private static async Task<decimal> BalanceAsync(HttpClient client, Guid accountId) =>
        (await client.GetFromJsonAsync<AccountDto>($"/api/v1/accounts/{accountId}", BankingApiFixture.Json))!.Balance;

    [Fact]
    public async Task Health_is_public_but_banking_endpoints_require_a_token()
    {
        var anonymous = api.AnonymousClient();

        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/accounts")).StatusCode);
    }

    [Fact]
    public async Task Deposit_transfer_replay_and_statement_end_to_end()
    {
        var alice = await api.ClientForAsync("alice-" + Guid.NewGuid().ToString("N")[..6]);
        var bob = await api.ClientForAsync("bob-" + Guid.NewGuid().ToString("N")[..6]);
        var aliceAccount = await OpenAsync(alice);
        var bobAccount = await OpenAsync(bob);
        Assert.True(Iban.IsValid(aliceAccount.Iban));

        await DepositAsync(aliceAccount.Id, 1_000m);

        var key = NewKey();
        var first = await TransferAsync(alice, aliceAccount.Id, bobAccount.Iban, 250.50m, key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var replay = await TransferAsync(alice, aliceAccount.Id, bobAccount.Iban, 250.50m, key);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(replay.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal((await Read<PostingResult>(first)).PostingId, (await Read<PostingResult>(replay)).PostingId);

        Assert.Equal(749.50m, await BalanceAsync(alice, aliceAccount.Id));
        Assert.Equal(250.50m, await BalanceAsync(bob, bobAccount.Id));

        var statement = await alice.GetFromJsonAsync<StatementDto>($"/api/v1/accounts/{aliceAccount.Id}/statement", BankingApiFixture.Json);
        Assert.Equal(2, statement!.Lines.Count);
        Assert.Equal(749.50m, statement.ClosingBalance);
        Assert.Equal(-250.50m, statement.Lines[^1].Amount);

        // Bob cannot look at Alice's account.
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/v1/accounts/{aliceAccount.Id}")).StatusCode);
    }

    [Fact]
    public async Task Parallel_transfers_never_overdraw_and_never_lose_money()
    {
        var alice = await api.ClientForAsync("alice-" + Guid.NewGuid().ToString("N")[..6]);
        var bob = await api.ClientForAsync("bob-" + Guid.NewGuid().ToString("N")[..6]);
        var from = await OpenAsync(alice);
        var to = await OpenAsync(bob);
        await DepositAsync(from.Id, 100m);

        // 20 concurrent transfers of 10 against a balance of 100.
        var responses = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => TransferAsync(alice, from.Id, to.Iban, 10m, NewKey())));

        var succeeded = responses.Count(r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.UnprocessableEntity, HttpStatusCode.Conflict }));
        Assert.InRange(succeeded, 1, 10);

        var fromBalance = await BalanceAsync(alice, from.Id);
        var toBalance = await BalanceAsync(bob, to.Id);
        Assert.Equal(100m - (10m * succeeded), fromBalance);
        Assert.Equal(10m * succeeded, toBalance);
        Assert.True(fromBalance >= 0);
    }

    [Fact]
    public async Task Invalid_requests_are_rejected_with_problem_details()
    {
        var alice = await api.ClientForAsync("alice-" + Guid.NewGuid().ToString("N")[..6]);
        var account = await OpenAsync(alice);
        await DepositAsync(account.Id, 50m);

        var badIban = await TransferAsync(alice, account.Id, "TR000000000000000000000000", 1m, NewKey());
        Assert.Equal(HttpStatusCode.BadRequest, badIban.StatusCode);
        Assert.Equal("application/problem+json", badIban.Content.Headers.ContentType?.MediaType);

        var other = await OpenAsync(await api.ClientForAsync("carol-" + Guid.NewGuid().ToString("N")[..6]));
        Assert.Equal(HttpStatusCode.BadRequest, (await TransferAsync(alice, account.Id, other.Iban, 1m, key: null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await TransferAsync(alice, account.Id, other.Iban, 1.001m, NewKey())).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await TransferAsync(alice, account.Id, other.Iban, 50.01m, NewKey())).StatusCode);

        // Customers cannot book cash deposits.
        var deposit = await alice.PostAsJsonAsync($"/api/v1/accounts/{account.Id}/deposits", new { amount = 1_000m }, BankingApiFixture.Json);
        Assert.Equal(HttpStatusCode.Forbidden, deposit.StatusCode);
    }

    [Fact]
    public async Task Profit_is_distributed_by_balance_days_once_per_period()
    {
        // EUR is used only by this test, so no other test's accounts take part in the pool.
        var small = await OpenAsync(await api.ClientForAsync("saver1-" + Guid.NewGuid().ToString("N")[..6]), AccountType.Participation, Currency.EUR);
        var large = await OpenAsync(await api.ClientForAsync("saver2-" + Guid.NewGuid().ToString("N")[..6]), AccountType.Participation, Currency.EUR);
        var periodStart = DateTimeOffset.UtcNow.AddDays(-1);
        await DepositAsync(small.Id, 1_000m);
        await DepositAsync(large.Id, 3_000m);
        await Task.Delay(1_000);
        var periodEnd = DateTimeOffset.UtcNow;

        var admin = await api.ClientForAsync("ops", staff: true);
        var request = new { currency = Currency.EUR, poolProfit = 1_000m, customerShareRatio = 0.8m, periodStart, periodEnd };
        var response = await admin.PostAsJsonAsync("/api/v1/admin/profit-distributions", request, BankingApiFixture.Json);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var result = await Read<ProfitDistributionResult>(response);
        Assert.Equal(800m, result.Distributed);
        Assert.Equal(200m, result.BankShare);
        var smallShare = result.Shares.Single(s => s.AccountId == small.Id).Amount;
        var largeShare = result.Shares.Single(s => s.AccountId == large.Id).Amount;
        Assert.Equal(800m, smallShare + largeShare);
        Assert.InRange(largeShare / smallShare, 2.8m, 3.2m);

        var again = await admin.PostAsJsonAsync("/api/v1/admin/profit-distributions", request, BankingApiFixture.Json);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, again.StatusCode);
    }
}
