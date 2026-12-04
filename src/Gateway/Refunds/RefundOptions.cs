using SupportPilot.Gateway.Refunds.Execution;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// The <c>Refunds</c> section: second-approval thresholds, the per-key rate limit of <c>/refund-requests</c> and the
/// execution of Approved requests.
/// </summary>
public sealed class RefundOptions
{
    public const string SectionName = "Refunds";

    /// <summary>
    /// Tenant, then currency (ISO 4217, uppercase), then amount: a request of that tenant and currency whose amount is
    /// strictly greater needs two approvals from two different approvers. See <see cref="RefundApprovalPolicy"/>.
    /// </summary>
    public Dictionary<string, Dictionary<string, decimal>> SecondApprovalThresholds { get; set; } = new();

    public RefundRateLimitOptions RateLimit { get; set; } = new();

    public RefundExecutionOptions Execution { get; set; } = new();
}

/// <summary>A fixed window per API key, shared by every <c>/refund-requests</c> endpoint.</summary>
public sealed class RefundRateLimitOptions
{
    public const int MaxPermitLimit = 10_000;

    public static readonly TimeSpan MaxWindow = TimeSpan.FromHours(1);

    /// <summary>Requests one key may make per window: 1 to 10 000.</summary>
    public int PermitLimit { get; set; } = 60;

    /// <summary>The window length: more than zero, at most one hour.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}
