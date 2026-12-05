using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// A stored refund request. <see cref="DecidedAt"/> and <see cref="DecidedBy"/> (the approver who made the final
/// decision) are set once it is decided. <see cref="ApprovedBy"/> lists the approvers that approved it, in order.
/// <see cref="Kind"/> never changes after the request is stored. <see cref="Amount"/> is the proposed amount and never
/// changes; <see cref="ApprovedAmount"/> is the request's approved amount once it is Approved, otherwise the first
/// approval's amount, and null while there is no approval. <see cref="OrderExecutedAmount"/> and
/// <see cref="OrderReservedAmount"/> come from the tenant's other stored requests for the same order and currency: what
/// their Executed and DeadLettered requests refunded or may have refunded (a DeadLettered outcome is unknown), and what
/// their Approved requests (approved, not yet executed: waiting, claimed or retrying) have reserved, each by its approved
/// amount. <see cref="OrderExecutedAmount"/> feeds only the order total that sets the approvers, never the approval cap.
/// Failed, Rejected and Pending requests count for neither.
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
    IReadOnlyList<string> ApprovedBy,
    decimal? ApprovedAmount,
    decimal OrderExecutedAmount,
    decimal OrderReservedAmount);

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

    /// <summary>The approval asked for more than the proposed amount; nothing changed.</summary>
    public sealed record AmountTooHigh : RefundDecisionResult;

    /// <summary>The approval's amount differs from the first approval's amount; nothing changed.</summary>
    public sealed record AmountDiffers : RefundDecisionResult;

    /// <summary>
    /// The approval's amount is more than <paramref name="RemainingAmount"/>, what the order still has to refund on the
    /// request's payments; nothing changed.
    /// </summary>
    public sealed record AmountExceedsRemaining(decimal RemainingAmount) : RefundDecisionResult;
}
