using Microsoft.Extensions.Options;

namespace SupportPilot.Gateway.Refunds;

/// <summary>How many different approvers a refund request needs, from <see cref="RefundOptions.SecondApprovalThresholds"/>.</summary>
public sealed class RefundApprovalPolicy
{
    private readonly RefundOptions _options;

    public RefundApprovalPolicy(IOptions<RefundOptions> options)
    {
        _options = options.Value;
    }

    /// <summary>
    /// 1 for a tenant with no thresholds. For a tenant with thresholds: 2 when the amount is strictly above the
    /// threshold of its currency, else 1; and 2 when the tenant has no threshold for the currency (fail closed).
    /// </summary>
    public int RequiredApprovals(string tenantId, string currency, decimal amount)
    {
        if (_options.SecondApprovalThresholds is null
            || !_options.SecondApprovalThresholds.TryGetValue(tenantId, out var thresholds)
            || thresholds is null)
        {
            return 1;
        }

        return thresholds.TryGetValue(currency, out var threshold) && amount <= threshold ? 1 : 2;
    }
}
