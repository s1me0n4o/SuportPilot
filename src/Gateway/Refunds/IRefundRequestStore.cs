namespace SupportPilot.Gateway.Refunds;

public interface IRefundRequestStore
{
    /// <summary>
    /// Up to <paramref name="limit"/> of the tenant's Pending requests, oldest <c>created_at</c> first, each with the
    /// approvers that have approved it so far and its order's executed and reserved amounts.
    /// </summary>
    Task<IReadOnlyList<RefundRequestView>> ListPendingAsync(string tenantId, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Applies one approver's decision to the tenant's request with <see cref="RefundDecisionRules"/>, in one
    /// transaction that locks the request: the status change (if any) and its <c>refund_decisions</c> audit row are
    /// written together, or nothing is. An approval of a Pending request first reads the order's
    /// <see cref="RefundBalance"/> with <see cref="IRefundBalanceReader"/> and is refused when it asks for more than the
    /// remaining amount less what the order's other Approved requests reserved; an unknown balance or a failed read throws,
    /// and nothing is written. The required approvers come from the order's total refunded-or-requested amount
    /// (<see cref="RefundApprovalPolicy.RequiredApprovals(string, RefundRequestView)"/>), read from the stored rows in the
    /// same transaction. An undefined action, a blank
    /// approver or key name, or an invalid
    /// <see cref="RefundDecisionCommand.Amount"/> (<see cref="RefundDecisionRules.ThrowIfInvalidAmount"/>) throws
    /// <see cref="ArgumentException"/>.
    /// </summary>
    Task<RefundDecisionResult> DecideAsync(RefundDecisionCommand command, CancellationToken cancellationToken);

    /// <summary>
    /// The ticket behind the tenant's request <paramref name="requestId"/>, whatever the request's status, or null when
    /// the tenant has no request with this id (another tenant's request included) or the ticket row belongs to another
    /// tenant than the request.
    /// </summary>
    Task<RefundTicketView?> GetTicketAsync(Guid requestId, string tenantId, CancellationToken cancellationToken);
}

/// <summary>
/// One approver's decision. The tenant, approver and key name come from the authenticated key, never the request.
/// <see cref="Amount"/> is the amount an approval approves: null means the full proposed amount, and it must be null for
/// a reject.
/// </summary>
public sealed record RefundDecisionCommand(
    Guid Id,
    string TenantId,
    RefundAction Action,
    string Approver,
    string KeyName,
    DateTimeOffset DecidedAt,
    decimal? Amount);
