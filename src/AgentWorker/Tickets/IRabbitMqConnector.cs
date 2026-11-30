using RabbitMQ.Client;

namespace SupportPilot.AgentWorker.Tickets;

public interface IRabbitMqConnector
{
    Task<IConnection> ConnectAsync(CancellationToken ct);
}
