namespace SupportPilot.Gateway.Refunds;

public interface IRefundRequestStore
{
    /// <summary>
    /// Up to <paramref name="limit"/> of the tenant's Pending requests, oldest <c>created_at</c> first, each with the
    /// approvers that have approved it so far.
    /// </summary>
    Task<IReadOnlyList<RefundRequestView>> ListPendingAsync(string tenantId, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Applies one approver's decision to the tenant's request with <see cref="RefundDecisionRules"/>, in one
    /// transaction that locks the request: the status change (if any) and its <c>refund_decisions</c> audit row are
    /// written together, or nothing is. An undefined action or a blank approver or key name throws
    /// <see cref="ArgumentException"/>.
    /// </summary>
    Task<RefundDecisionResult> DecideAsync(RefundDecisionCommand command, CancellationToken cancellationToken);
}

/// <summary>
/// One approver's decision. The tenant, approver and key name come from the authenticated key, never the request.
/// </summary>
public sealed record RefundDecisionCommand(
    Guid Id,
    string TenantId,
    RefundAction Action,
    string Approver,
    string KeyName,
    DateTimeOffset DecidedAt);
