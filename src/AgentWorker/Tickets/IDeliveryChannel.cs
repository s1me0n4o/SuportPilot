using RabbitMQ.Client;

namespace SupportPilot.AgentWorker.Tickets;

/// <summary>
/// The broker operations <see cref="TicketDeliveryHandler"/> needs, so it can be tested without a broker.
/// </summary>
public interface IDeliveryChannel
{
    Task AckAsync(ulong deliveryTag, CancellationToken ct);

    Task NackAsync(ulong deliveryTag, bool requeue, CancellationToken ct);

    /// <summary>
    /// Publishes to <paramref name="queue"/> through the default exchange. Completes after the broker confirms.
    /// </summary>
    Task PublishAsync(string queue, BasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken ct);
}
