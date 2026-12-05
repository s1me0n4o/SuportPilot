using Microsoft.Extensions.Options;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// How many different approvers a refund request needs: always two for a clawback, otherwise from
/// <see cref="RefundOptions.SecondApprovalThresholds"/>.
/// </summary>
public sealed class RefundApprovalPolicy
{
    private readonly RefundOptions _options;

    public RefundApprovalPolicy(IOptions<RefundOptions> options)
    {
        _options = options.Value;
    }

    /// <summary>
    /// The approvers <paramref name="request"/> needs, so that splitting an order into several requests cannot dodge
    /// the threshold: the amount compared with the threshold is the order's total refunded-or-requested amount (what
    /// the tenant's other requests for the order executed, may have executed (DeadLettered) and reserved, plus this
    /// request's proposed amount), and never
    /// less than the proposed amount. It is read only from stored rows, never from an approval's body, so a partial
    /// approval never lowers it. A clawback always needs two.
    /// </summary>
    public int RequiredApprovals(string tenantId, RefundRequestView request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var orderTotal = request.OrderExecutedAmount + request.OrderReservedAmount + request.Amount;
        return RequiredApprovals(tenantId, request.Currency, Math.Max(orderTotal, request.Amount), request.Kind);
    }

    /// <summary>
    /// 2 for a <see cref="RefundRequestKind.Clawback"/>, whatever the amount and the thresholds: the freelancer has
    /// already been paid. For a <see cref="RefundRequestKind.Refund"/>: 1 for a tenant with no thresholds; for a tenant
    /// with thresholds, 2 when the amount is strictly above the threshold of its currency, else 1, and 2 when the tenant
    /// has no threshold for the currency (fail closed).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a defined kind.</exception>
    public int RequiredApprovals(string tenantId, string currency, decimal amount, RefundRequestKind kind)
    {
        switch (kind)
        {
            case RefundRequestKind.Clawback:
                return 2;
            case RefundRequestKind.Refund:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown refund request kind.");
        }

        if (_options.SecondApprovalThresholds is null
            || !_options.SecondApprovalThresholds.TryGetValue(tenantId, out var thresholds)
            || thresholds is null)
        {
            return 1;
        }

        return thresholds.TryGetValue(currency, out var threshold) && amount <= threshold ? 1 : 2;
    }
}
