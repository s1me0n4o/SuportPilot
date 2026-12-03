using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

/// <summary>A stored refund request. <see cref="DecidedAt"/> and <see cref="DecidedBy"/> are set once it is decided.</summary>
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
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt,
    string? DecidedBy);

/// <summary>The outcome of <see cref="IRefundRequestStore.DecideAsync"/>.</summary>
public abstract record RefundDecisionResult
{
    private RefundDecisionResult()
    {
    }

    /// <summary>The request was Pending and is now decided.</summary>
    public sealed record Decided(RefundRequestView Request) : RefundDecisionResult;

    /// <summary>The tenant has no request with this id (including when the id belongs to another tenant).</summary>
    public sealed record NotFound : RefundDecisionResult;

    /// <summary>The request exists but is no longer Pending; nothing changed.</summary>
    public sealed record AlreadyDecided(RefundRequestStatus Current) : RefundDecisionResult;
}
