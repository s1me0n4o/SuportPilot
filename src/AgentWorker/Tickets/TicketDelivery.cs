using RabbitMQ.Client;

namespace SupportPilot.AgentWorker.Tickets;

/// <summary>
/// One message taken from the submitted queue. <see cref="Body"/> is a copy owned by the delivery.
/// </summary>
public sealed record TicketDelivery(ulong DeliveryTag, IReadOnlyBasicProperties Properties, ReadOnlyMemory<byte> Body);
