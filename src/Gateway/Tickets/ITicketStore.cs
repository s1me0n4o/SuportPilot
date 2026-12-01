namespace SupportPilot.Gateway.Tickets;

public interface ITicketStore
{
    Task AddAsync(Ticket ticket, CancellationToken cancellationToken);

    /// <summary>
    /// The tenant's ticket with this id, or null when the tenant has none (including when the id
    /// belongs to another tenant).
    /// </summary>
    Task<TicketView?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken);
}
