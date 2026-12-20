using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.PostgreSql;
using Xunit;

namespace ParticipationBanking.IntegrationTests;

/// <summary>Starts a real PostgreSQL in Docker and the API in-process against it.</summary>
public sealed class BankingApiFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("banking")
        .WithUsername("banking")
        .WithPassword("banking")
        .Build();

    private WebApplicationFactory<Program>? _factory;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        // Read by Program.cs while the host is being built, so set it before the factory starts.
        Environment.SetEnvironmentVariable("ConnectionStrings__Banking", _postgres.GetConnectionString());
        Environment.SetEnvironmentVariable("Messaging__Enabled", "false");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Testing"));
        _ = _factory.Server; // boot + initialise the database
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await _postgres.DisposeAsync();
    }

    public async Task<HttpClient> ClientForAsync(string subject, bool staff = false)
    {
        var client = _factory!.CreateClient();
        var response = await client.PostAsJsonAsync("/dev/token", new { subject, staff });
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(Json);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token!.AccessToken);
        return client;
    }

    public HttpClient AnonymousClient() => _factory!.CreateClient();

    private sealed record TokenResponse([property: JsonPropertyName("access_token")] string AccessToken);
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<BankingApiFixture>
{
    public const string Name = "api";
}
