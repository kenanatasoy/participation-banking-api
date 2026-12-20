using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ParticipationBanking.Application;
using ParticipationBanking.Infrastructure.Persistence;

namespace ParticipationBanking.Infrastructure.Messaging;

public sealed class OutboxMessage
{
    public OutboxMessage(Guid id, string type, string payload, DateTimeOffset occurredAt)
    {
        Id = id;
        Type = type;
        Payload = payload;
        OccurredAt = occurredAt;
    }

    public Guid Id { get; private set; }

    public string Type { get; private set; }

    public string Payload { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    public DateTimeOffset? ProcessedAt { get; set; }

    public int Attempts { get; set; }

    public string? LastError { get; set; }
}

internal sealed class EfOutbox(BankingDbContext db) : IOutbox
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public void Enqueue(IIntegrationEvent @event)
    {
        var payload = JsonSerializer.Serialize(@event, @event.GetType(), Json);
        db.OutboxMessages.Add(new OutboxMessage(@event.EventId, @event.Type, payload, @event.OccurredAt));
    }
}

public interface IMessagePublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken ct);
}

/// <summary>Used when no broker is configured (local runs, tests): logs instead of publishing.</summary>
internal sealed class LoggingPublisher(ILogger<LoggingPublisher> logger) : IMessagePublisher
{
    public Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        logger.LogInformation("Outbox event {Type} {Id}: {Payload}", message.Type, message.Id, message.Payload);
        return Task.CompletedTask;
    }
}

public sealed class MessagingOptions
{
    public const string Section = "Messaging";

    public bool Enabled { get; set; }

    public string ConnectionString { get; set; } = "amqp://guest:guest@localhost:5672/";

    public string Exchange { get; set; } = "banking.events";

    public int PollIntervalMs { get; set; } = 1000;

    public int BatchSize { get; set; } = 50;
}

/// <summary>
/// Relays committed outbox rows to the broker (at-least-once). Rows are claimed with
/// FOR UPDATE SKIP LOCKED, so several API instances can run the relay without double-publishing a batch.
/// Consumers should de-duplicate on the message id.
/// </summary>
internal sealed class OutboxProcessor(
    IServiceScopeFactory scopes,
    IMessagePublisher publisher,
    IOptions<MessagingOptions> options,
    ILogger<OutboxProcessor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromMilliseconds(options.Value.PollIntervalMs);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessBatchAsync(stoppingToken);
                if (processed == 0)
                {
                    await Task.Delay(delay, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Outbox relay failed; retrying");
                await Task.Delay(delay * 5, stoppingToken);
            }
        }
    }

    internal async Task<int> ProcessBatchAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BankingDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var batch = await db.OutboxMessages
            .FromSqlRaw("""
                SELECT * FROM "OutboxMessages"
                WHERE "ProcessedAt" IS NULL AND "Attempts" < 10
                ORDER BY "OccurredAt"
                LIMIT {0}
                FOR UPDATE SKIP LOCKED
                """, options.Value.BatchSize)
            .ToListAsync(ct);

        foreach (var message in batch)
        {
            try
            {
                await publisher.PublishAsync(message, ct);
                message.ProcessedAt = DateTimeOffset.UtcNow;
                message.LastError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                message.Attempts++;
                message.LastError = ex.Message.Length > 2000 ? ex.Message[..2000] : ex.Message;
                logger.LogWarning(ex, "Publishing outbox message {Id} failed (attempt {Attempt})", message.Id, message.Attempts);
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return batch.Count;
    }
}
