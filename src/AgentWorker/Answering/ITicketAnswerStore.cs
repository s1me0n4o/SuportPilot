using SupportPilot.AgentWorker.Refunds;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// The stored ticket the worker answers: its tenant and requester (the only source of the ticket context), its
/// status and the customer's text.
/// </summary>
public sealed record StoredTicket(string TenantId, string RequesterId, TicketStatus Status, string Subject, string Body);

/// <summary>What saving an answer did.</summary>
public enum AnswerSaveResult
{
    /// <summary>No row changed (not found, other tenant, or already answered); no refund request was stored.</summary>
    NotSaved,

    /// <summary>The answer was saved; there was no refund proposal.</summary>
    Saved,

    /// <summary>The answer was saved together with a new Pending refund request.</summary>
    SavedWithRefundRequest,

    /// <summary>The answer was saved; the order already had a Pending refund request, so no row was added.</summary>
    RefundAlreadyPending,

    /// <summary>
    /// The order's Approved refund requests already reserved the proposed amount: no row was added, and the hand-off
    /// answer was saved instead of the given one.
    /// </summary>
    NothingLeftToRefund,
}

public interface ITicketAnswerStore
{
    /// <summary>The tenant's ticket with this id, or null when the tenant has no ticket with this id.</summary>
    Task<StoredTicket?> GetAsync(Guid ticketId, string tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// Stores the answer and marks the ticket Answered, only while it is still Pending, and, when
    /// <paramref name="refund"/> is set, stores it as a Pending refund request in the same transaction. The request's
    /// tenant, ticket and requester come from the stored ticket row. Its amount is the proposed amount (already the live
    /// remainder from the shared refund ledger, so Executed requests are not subtracted) minus what the order's Approved
    /// refund requests reserved; when nothing is left, no request is stored and the hand-off
    /// answer replaces <paramref name="answer"/> (<see cref="AnswerSaveResult.NothingLeftToRefund"/>). Failures roll back
    /// and propagate.
    /// </summary>
    Task<AnswerSaveResult> SaveAnswerAsync(
        Guid ticketId,
        string tenantId,
        string answer,
        RefundProposal? refund,
        DateTimeOffset answeredAt,
        CancellationToken cancellationToken);
}
