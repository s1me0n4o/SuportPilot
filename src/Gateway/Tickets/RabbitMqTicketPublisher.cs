using RabbitMQ.Client;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tickets;

/// <summary>
/// Publishes <see cref="TicketSubmitted"/> to the durable <see cref="TicketQueues.Submitted"/> queue with
/// publisher confirms. Connects lazily on first publish and reconnects when the connection or channel closed.
/// </summary>
public sealed class RabbitMqTicketPublisher : ITicketPublisher, IAsyncDisposable
{
    public const string MessageType = "ticket.submitted";
    public const string ContentType = "application/json";

    private readonly string _connectionString;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IConnection? _connection;
    private IChannel? _channel;

    public RabbitMqTicketPublisher(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task PublishAsync(TicketSubmitted message, CancellationToken cancellationToken)
    {
        var properties = new BasicProperties
        {
            Persistent = true,
            ContentType = ContentType,
            MessageId = message.TicketId.ToString(),
            Type = MessageType,
        };
        var body = message.ToUtf8Json();

        // Channels are not thread-safe: connection setup and publishes are serialized.
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var channel = await GetChannelAsync(cancellationToken);
            try
            {
                // Completes after the broker confirms; throws on a nack or an unroutable (returned) message.
                await channel.BasicPublishAsync(
                    exchange: string.Empty,
                    routingKey: TicketQueues.Submitted,
                    mandatory: true,
                    basicProperties: properties,
                    body: body,
                    cancellationToken: cancellationToken);
            }
            catch
            {
                // The channel state is unknown after a failed or cancelled publish: start fresh next time.
                await CloseAsync();
                throw;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync();
        try
        {
            await CloseAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is { IsOpen: true } && _connection is { IsOpen: true })
        {
            return _channel;
        }

        await CloseAsync();

        var factory = new ConnectionFactory { Uri = new Uri(_connectionString) };
        _connection = await factory.CreateConnectionAsync(cancellationToken);
        _channel = await _connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            cancellationToken);
        await _channel.QueueDeclareAsync(
            queue: TicketQueues.Submitted,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        return _channel;
    }

    private async Task CloseAsync()
    {
        var channel = _channel;
        var connection = _connection;
        _channel = null;
        _connection = null;

        if (channel is not null)
        {
            try
            {
                await channel.DisposeAsync();
            }
            catch (Exception)
            {
                // Best effort: the channel may already be broken.
            }
        }

        if (connection is not null)
        {
            try
            {
                await connection.DisposeAsync();
            }
            catch (Exception)
            {
                // Best effort: the connection may already be broken.
            }
        }
    }
}
