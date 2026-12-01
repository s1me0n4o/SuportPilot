using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

public interface ITicketAnswerStore
{
    /// <summary>The ticket's status, or null when the tenant has no ticket with this id.</summary>
    Task<TicketStatus?> GetStatusAsync(Guid ticketId, string tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// Stores the answer and marks the ticket Answered, only while it is still Pending.
    /// Returns false when no row changed (not found, other tenant, or already answered).
    /// </summary>
    Task<bool> SaveAnswerAsync(Guid ticketId, string tenantId, string answer, DateTimeOffset answeredAt, CancellationToken cancellationToken);
}
