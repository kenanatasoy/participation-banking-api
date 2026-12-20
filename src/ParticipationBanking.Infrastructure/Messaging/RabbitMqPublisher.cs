using System.Text;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace ParticipationBanking.Infrastructure.Messaging;

/// <summary>Publishes outbox messages to a durable topic exchange with publisher confirms.</summary>
internal sealed class RabbitMqPublisher(IOptions<MessagingOptions> options) : IMessagePublisher, IDisposable
{
    private readonly object _gate = new();
    private IConnection? _connection;
    private IModel? _channel;

    public Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        lock (_gate)
        {
            var channel = EnsureChannel();
            var props = channel.CreateBasicProperties();
            props.Persistent = true;
            props.MessageId = message.Id.ToString();
            props.Type = message.Type;
            props.ContentType = "application/json";
            props.Timestamp = new AmqpTimestamp(message.OccurredAt.ToUnixTimeSeconds());

            channel.BasicPublish(options.Value.Exchange, message.Type, false, props, Encoding.UTF8.GetBytes(message.Payload));
            channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
        }

        return Task.CompletedTask;
    }

    private IModel EnsureChannel()
    {
        if (_channel is { IsOpen: true })
        {
            return _channel;
        }

        _channel?.Dispose();
        if (_connection is not { IsOpen: true })
        {
            _connection?.Dispose();
            var factory = new ConnectionFactory
            {
                Uri = new Uri(options.Value.ConnectionString),
                ClientProvidedName = "participation-banking-api",
                AutomaticRecoveryEnabled = true,
            };
            _connection = factory.CreateConnection();
        }

        _channel = _connection.CreateModel();
        _channel.ExchangeDeclare(options.Value.Exchange, ExchangeType.Topic, durable: true, autoDelete: false);
        _channel.ConfirmSelect();
        return _channel;
    }

    public void Dispose()
    {
        _channel?.Dispose();
        _connection?.Dispose();
    }
}
