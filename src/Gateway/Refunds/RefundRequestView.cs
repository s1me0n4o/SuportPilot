using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// A stored refund request. <see cref="DecidedAt"/> and <see cref="DecidedBy"/> (the approver who made the final
/// decision) are set once it is decided. <see cref="ApprovedBy"/> lists the approvers that approved it, in order.
/// <see cref="Kind"/> never changes after the request is stored.
/// </summary>
public sealed record RefundRequestView(
    Guid Id,
    Guid TicketId,
    string RequesterId,
    string OrderId,
    IReadOnlyList<string> PaymentIds,
    decimal Amount,
    string Currency,
    string Reason,
    RefundRequestStatus Status,
    RefundRequestKind Kind,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt,
    string? DecidedBy,
    IReadOnlyList<string> ApprovedBy);

/// <summary>The outcome of <see cref="IRefundRequestStore.DecideAsync"/>.</summary>
public abstract record RefundDecisionResult
{
    private RefundDecisionResult()
    {
    }

    /// <summary>
    /// The decision was applied: the request is now Approved or Rejected, or it stays Pending with one more approval
    /// while it awaits a second, different approver.
    /// </summary>
    public sealed record Decided(RefundRequestView Request) : RefundDecisionResult;

    /// <summary>The tenant has no request with this id (including when the id belongs to another tenant).</summary>
    public sealed record NotFound : RefundDecisionResult;

    /// <summary>The request exists but is no longer Pending; nothing changed.</summary>
    public sealed record AlreadyDecided(RefundRequestStatus Current) : RefundDecisionResult;

    /// <summary>This approver has already approved the Pending request; nothing changed.</summary>
    public sealed record SameApprover : RefundDecisionResult;
}
