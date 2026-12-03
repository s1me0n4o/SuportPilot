namespace SupportPilot.Gateway.Refunds;

/// <summary>A refund request as the approval endpoints return it. <see cref="Status"/> is the status name.</summary>
public sealed record RefundRequestResponse(
    Guid Id,
    Guid TicketId,
    string RequesterId,
    string OrderId,
    IReadOnlyList<string> PaymentIds,
    decimal Amount,
    string Currency,
    string Reason,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt,
    string? DecidedBy)
{
    public static RefundRequestResponse From(RefundRequestView view) => new(
        view.Id, view.TicketId, view.RequesterId, view.OrderId, view.PaymentIds, view.Amount, view.Currency, view.Reason,
        view.Status.ToString(), view.CreatedAt, view.DecidedAt, view.DecidedBy);
}

/// <summary>Body of <c>GET /refund-requests</c>.</summary>
public sealed record RefundRequestListResponse(IReadOnlyList<RefundRequestResponse> Items);
