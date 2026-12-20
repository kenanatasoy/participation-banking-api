using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ParticipationBanking.Application;
using ParticipationBanking.Domain;
using ParticipationBanking.Infrastructure.Messaging;
using ParticipationBanking.Infrastructure.Persistence;

namespace ParticipationBanking.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Banking")
            ?? throw new InvalidOperationException("Connection string 'Banking' is not configured.");

        services.AddDbContext<BankingDbContext>(o => o.UseNpgsql(connectionString));

        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<IPostingRepository, PostingRepository>();
        services.AddScoped<IIdempotencyStore, IdempotencyStore>();
        services.AddScoped<IProfitDistributionRuns, ProfitDistributionRuns>();
        services.AddScoped<IOutbox, EfOutbox>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IAccountNumberGenerator, RandomAccountNumberGenerator>();

        services.AddScoped<AccountService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ProfitDistributionService>();

        services.Configure<MessagingOptions>(configuration.GetSection(MessagingOptions.Section));
        var messaging = configuration.GetSection(MessagingOptions.Section).Get<MessagingOptions>() ?? new MessagingOptions();
        if (messaging.Enabled)
        {
            services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();
        }
        else
        {
            services.AddSingleton<IMessagePublisher, LoggingPublisher>();
        }

        services.AddHostedService<OutboxProcessor>();
        return services;
    }

    /// <summary>Creates the schema (if needed) and seeds one cash-settlement and one profit-pool account per currency.</summary>
    public static async Task InitializeDatabaseAsync(IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BankingDbContext>();
        var numbers = scope.ServiceProvider.GetRequiredService<IAccountNumberGenerator>();
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseInitializer");

        // Retry briefly: in docker-compose the database may still be starting.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await db.Database.EnsureCreatedAsync(ct);
                break;
            }
            catch (Exception ex) when (attempt < 10 && ex is not OperationCanceledException)
            {
                logger.LogWarning("Database not ready ({Message}), retrying...", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }

        foreach (var currency in Enum.GetValues<Currency>())
        {
            foreach (var kind in new[] { SystemAccountKind.CashSettlement, SystemAccountKind.ProfitPool })
            {
                var exists = await db.Accounts.AnyAsync(a => a.SystemKind == kind && a.Currency == currency, ct);
                if (!exists)
                {
                    db.Accounts.Add(Account.OpenSystemAccount(kind, currency, numbers.Next(), clock.UtcNow));
                }
            }
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another instance seeded concurrently; the unique index kept the data consistent.
            db.ChangeTracker.Clear();
        }
    }
}
