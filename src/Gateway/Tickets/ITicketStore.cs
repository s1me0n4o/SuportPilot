namespace SupportPilot.Gateway.Tickets;

public interface ITicketStore
{
    Task AddAsync(Ticket ticket, CancellationToken cancellationToken);

    /// <summary>
    /// The tenant's ticket with this id, or null when the tenant has none (including when the id
    /// belongs to another tenant).
    /// </summary>
    Task<TicketView?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// Sets <c>published_at</c> for the ticket when it is still NULL. No-op when already set or unknown.
    /// </summary>
    Task MarkPublishedAsync(Guid id, DateTimeOffset publishedAt, CancellationToken cancellationToken);
}
