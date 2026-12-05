using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// A refund request as the approval endpoints return it. <see cref="Status"/> is the status name, <see cref="Kind"/>
/// <c>refund</c> or <c>clawback</c>,
/// <see cref="ApprovedBy"/> the approvers so far, and <see cref="RequiredApprovals"/> how many different approvers the
/// request needs under the current <see cref="RefundApprovalPolicy"/>. <see cref="Amount"/> is always the full amount the
/// McpServer computed from the order's payments, never a part the customer asked for; <see cref="Reason"/> is unchecked
/// customer text (the customer's request in the model's words), so a partial amount named there is not what an approval
/// pays out.
/// </summary>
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
    string Kind,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt,
    string? DecidedBy,
    IReadOnlyList<string> ApprovedBy,
    int RequiredApprovals)
{
    public static RefundRequestResponse From(RefundRequestView view, string tenantId, RefundApprovalPolicy policy) => new(
        view.Id, view.TicketId, view.RequesterId, view.OrderId, view.PaymentIds, view.Amount, view.Currency, view.Reason,
        view.Status.ToString(), RefundRequestKindText.ToStored(view.Kind), view.CreatedAt, view.DecidedAt, view.DecidedBy,
        view.ApprovedBy.ToArray(), policy.RequiredApprovals(tenantId, view.Currency, view.Amount, view.Kind));
}

/// <summary>Body of <c>GET /refund-requests</c>.</summary>
public sealed record RefundRequestListResponse(IReadOnlyList<RefundRequestResponse> Items);
