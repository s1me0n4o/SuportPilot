namespace SupportPilot.AgentWorker.Agent;

public interface IToolSessionFactory
{
    /// <summary>
    /// Starts a tool session for the ticket context. Throws when the server cannot start or does not complete the
    /// handshake in time, so the ticket goes through the queue's retry path.
    /// </summary>
    Task<IToolSession> StartAsync(AgentTicketContext context, CancellationToken cancellationToken);
}
