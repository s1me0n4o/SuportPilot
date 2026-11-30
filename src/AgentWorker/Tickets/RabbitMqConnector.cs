using RabbitMQ.Client;

namespace SupportPilot.AgentWorker.Tickets;

/// <summary>
/// Opens a recovering RabbitMQ connection from <c>ConnectionStrings:RabbitMq</c>, read when connecting.
/// </summary>
public sealed class RabbitMqConnector : IRabbitMqConnector
{
    public const string ConnectionName = "RabbitMq";
    public const string ClientProvidedName = "supportpilot-agentworker";

    /// <summary>
    /// The error for a missing connection string. It names the key only, never any connection-string content.
    /// </summary>
    public const string MissingConnectionStringMessage = "The connection string 'ConnectionStrings:RabbitMq' is not configured.";

    private readonly IConfiguration _configuration;

    public RabbitMqConnector(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public async Task<IConnection> ConnectAsync(CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString(ConnectionName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(MissingConnectionStringMessage);
        }

        var factory = new ConnectionFactory
        {
            Uri = new Uri(connectionString),
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            ClientProvidedName = ClientProvidedName,
        };
        return await factory.CreateConnectionAsync(ct);
    }
}
