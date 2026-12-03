using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

public interface IRefundRequestStore
{
    /// <summary>Up to <paramref name="limit"/> of the tenant's Pending requests, oldest <c>created_at</c> first.</summary>
    Task<IReadOnlyList<RefundRequestView>> ListPendingAsync(string tenantId, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the tenant's Pending request to <paramref name="decision"/> in one atomic step, so of two concurrent
    /// decisions at most one succeeds. <paramref name="decision"/> must be <see cref="RefundRequestStatus.Approved"/>
    /// or <see cref="RefundRequestStatus.Rejected"/>; anything else throws <see cref="ArgumentException"/>.
    /// </summary>
    Task<RefundDecisionResult> DecideAsync(
        Guid id,
        string tenantId,
        RefundRequestStatus decision,
        string decidedBy,
        DateTimeOffset decidedAt,
        CancellationToken cancellationToken);
}
