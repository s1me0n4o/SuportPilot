using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// The stored ticket the worker answers: its tenant and requester (the only source of the ticket context), its
/// status and the customer's text.
/// </summary>
public sealed record StoredTicket(string TenantId, string RequesterId, TicketStatus Status, string Subject, string Body);

public interface ITicketAnswerStore
{
    /// <summary>The tenant's ticket with this id, or null when the tenant has no ticket with this id.</summary>
    Task<StoredTicket?> GetAsync(Guid ticketId, string tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// Stores the answer and marks the ticket Answered, only while it is still Pending.
    /// Returns false when no row changed (not found, other tenant, or already answered).
    /// </summary>
    Task<bool> SaveAnswerAsync(Guid ticketId, string tenantId, string answer, DateTimeOffset answeredAt, CancellationToken cancellationToken);
}
