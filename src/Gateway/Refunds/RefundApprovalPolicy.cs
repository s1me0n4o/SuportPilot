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
