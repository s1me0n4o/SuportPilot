using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// A refund request as the approval endpoints return it. <see cref="Status"/> is the status name, <see cref="Kind"/>
/// <c>refund</c> or <c>clawback</c>,
/// <see cref="ApprovedBy"/> the approvers so far, and <see cref="RequiredApprovals"/> how many different approvers the
/// request needs under the current <see cref="RefundApprovalPolicy"/>, from the order's total refunded-or-requested amount
/// (<see cref="RefundApprovalPolicy.RequiredApprovals(string, RefundRequestView)"/>), never from an approved amount.
/// <see cref="Amount"/> is the proposed amount: the full amount the McpServer computed from the order's payments, never a
/// part the customer asked for. <see cref="ApprovedAmount"/> is what the approval pays out: the request's approved amount
/// once Approved, otherwise the first approval's amount, and null before any approval; an approver may approve less than
/// <see cref="Amount"/>. <see cref="RefundedAmount"/> (what the order has already been refunded) comes from the live
/// marketplace when the response is made. <see cref="ReservedAmount"/> is what the tenant's other Approved, not yet
/// executed requests for the order have reserved (their approved amounts, from the stored rows).
/// <see cref="RemainingAmount"/> is what is still refundable on the request's payments less <see cref="ReservedAmount"/>,
/// never below zero: the most an approval can approve. <see cref="RefundedAmount"/> and <see cref="RemainingAmount"/> are
/// null when the marketplace cannot be read.
/// <see cref="Reason"/> is still unchecked customer text (the customer's request in the model's
/// words), so a partial amount named there is never paid out by itself.
/// </summary>
public sealed record RefundRequestResponse(
    Guid Id,
    Guid TicketId,
    string RequesterId,
    string OrderId,
    IReadOnlyList<string> PaymentIds,
    decimal Amount,
    decimal? ApprovedAmount,
    decimal? RefundedAmount,
    decimal ReservedAmount,
    decimal? RemainingAmount,
    string Currency,
    string Reason,
    string Status,
    string Kind,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt,
    string? DecidedBy,
    IReadOnlyList<string> ApprovedBy,
    int RequiredApprovals)
{
    public static RefundRequestResponse From(
        RefundRequestView view, string tenantId, RefundApprovalPolicy policy, RefundBalance? balance) => new(
        view.Id, view.TicketId, view.RequesterId, view.OrderId, view.PaymentIds, view.Amount, view.ApprovedAmount,
        balance?.RefundedAmount, view.OrderReservedAmount, balance?.RemainingAfter(view.OrderReservedAmount), view.Currency,
        view.Reason,
        view.Status.ToString(), RefundRequestKindText.ToStored(view.Kind), view.CreatedAt, view.DecidedAt, view.DecidedBy,
        view.ApprovedBy.ToArray(), policy.RequiredApprovals(tenantId, view));
}

/// <summary>Body of <c>GET /refund-requests</c>.</summary>
public sealed record RefundRequestListResponse(IReadOnlyList<RefundRequestResponse> Items);
