using RabbitMQ.Client;

namespace SupportPilot.AgentWorker.Tickets;

/// <summary>
/// <see cref="IDeliveryChannel"/> over an <see cref="IChannel"/> with publisher confirms enabled and tracked.
/// </summary>
public sealed class RabbitMqDeliveryChannel : IDeliveryChannel
{
    private readonly IChannel _channel;

    public RabbitMqDeliveryChannel(IChannel channel)
    {
        _channel = channel;
    }

    public Task AckAsync(ulong deliveryTag, CancellationToken ct) =>
        _channel.BasicAckAsync(deliveryTag, multiple: false, ct).AsTask();

    public Task NackAsync(ulong deliveryTag, bool requeue, CancellationToken ct) =>
        _channel.BasicNackAsync(deliveryTag, multiple: false, requeue, ct).AsTask();

    // mandatory: an unroutable message (missing queue) throws instead of being dropped.
    public Task PublishAsync(string queue, BasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken ct) =>
        _channel.BasicPublishAsync(string.Empty, queue, mandatory: true, properties, body, ct).AsTask();
}
