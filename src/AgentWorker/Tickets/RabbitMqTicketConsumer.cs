using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace SupportPilot.AgentWorker.Tickets;

/// <summary>
/// Consumes the submitted queue one message at a time and hands each delivery to
/// <see cref="TicketDeliveryHandler"/>. Retries the initial connection while the broker is down;
/// the client's automatic recovery handles later drops.
/// </summary>
public sealed class RabbitMqTicketConsumer : BackgroundService
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly IRabbitMqConnector _connector;
    private readonly TicketTopology _topology;
    private readonly TicketDeliveryHandler _deliveryHandler;
    private readonly TicketConsumerOptions _options;
    private readonly ILogger<RabbitMqTicketConsumer> _logger;

    public RabbitMqTicketConsumer(
        IRabbitMqConnector connector,
        TicketTopology topology,
        TicketDeliveryHandler deliveryHandler,
        IOptions<TicketConsumerOptions> options,
        ILogger<RabbitMqTicketConsumer> logger)
    {
        _connector = connector;
        _topology = topology;
        _deliveryHandler = deliveryHandler;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();

        var connection = await ConnectAsync(stoppingToken);
        if (connection is null)
        {
            return;
        }

        IChannel? channel = null;
        string? consumerTag = null;
        try
        {
            channel = await connection.CreateChannelAsync(
                new CreateChannelOptions(
                    publisherConfirmationsEnabled: true,
                    publisherConfirmationTrackingEnabled: true,
                    consumerDispatchConcurrency: 1),
                stoppingToken);
            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, stoppingToken);
            await _topology.DeclareAsync(channel, stoppingToken);

            var deliveryChannel = new RabbitMqDeliveryChannel(channel);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, ea) => _deliveryHandler.HandleAsync(
                new TicketDelivery(ea.DeliveryTag, ea.BasicProperties, ea.Body.ToArray()),
                deliveryChannel,
                stoppingToken);

            consumerTag = await channel.BasicConsumeAsync(_topology.SubmittedQueue, autoAck: false, consumer, stoppingToken);
            _logger.LogInformation("Consuming tickets from {Queue}", _topology.SubmittedQueue);

            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            await CloseAsync(connection, channel, consumerTag);
        }
    }

    private async Task<IConnection?> ConnectAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                return await _connector.ConnectAsync(stoppingToken);
            }
            catch (InvalidOperationException exception) when (exception.Message == RabbitMqConnector.MissingConnectionStringMessage)
            {
                // Configuration error: retrying cannot help, so stop the host.
                throw;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    "Connecting to RabbitMQ failed with {ErrorType}; retrying in {ReconnectDelay}",
                    exception.GetType().FullName, _options.ReconnectDelay);
            }

            try
            {
                await Task.Delay(_options.ReconnectDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        return null;
    }

    private async Task CloseAsync(IConnection connection, IChannel? channel, string? consumerTag)
    {
        using var timeout = new CancellationTokenSource(ShutdownTimeout);
        if (channel is not null)
        {
            if (consumerTag is not null)
            {
                try
                {
                    await channel.BasicCancelAsync(consumerTag, noWait: false, timeout.Token);
                }
                catch (Exception exception)
                {
                    _logger.LogDebug("Cancelling the consumer failed with {ErrorType}", exception.GetType().FullName);
                }
            }

            try
            {
                await channel.DisposeAsync();
            }
            catch (Exception)
            {
                // Best effort: the channel may already be broken.
            }
        }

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
