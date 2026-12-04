using System.Security.Claims;
using System.Threading.RateLimiting;
using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// The partition of the <see cref="RefundRequestEndpoints.RateLimitPolicy"/> limiter: one fixed window per API key name
/// (unique per configuration), so each key has its own budget. A principal without a key name fails closed: it lands in
/// one shared partition with no permits, so every such request gets <c>429</c> instead of sharing an unnamed budget.
/// </summary>
public static class RefundRateLimitPartition
{
    // Key names are never empty or blank (ApiKeyOptionsValidator), so this key cannot collide with a real key.
    private const string MissingKeyName = "";

    public static RateLimitPartition<string> For(ClaimsPrincipal user, RefundRateLimitOptions rateLimit)
    {
        var keyName = user.FindFirst(TenantClaims.KeyNameClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return RateLimitPartition.Get<string>(MissingKeyName, _ => new NoPermitsRateLimiter());
        }

        return RateLimitPartition.GetFixedWindowLimiter(
            keyName,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = rateLimit.PermitLimit,
                Window = rateLimit.Window,
                QueueLimit = 0,
            });
    }

    /// <summary>Refuses every request (the built-in limiters cannot be configured with zero permits).</summary>
    private sealed class NoPermitsRateLimiter : RateLimiter
    {
        public override TimeSpan? IdleDuration => null;

        public override RateLimiterStatistics? GetStatistics() => null;

        protected override RateLimitLease AttemptAcquireCore(int permitCount) => RefusedLease.Instance;

        protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken) =>
            ValueTask.FromResult<RateLimitLease>(RefusedLease.Instance);
    }

    private sealed class RefusedLease : RateLimitLease
    {
        public static readonly RefusedLease Instance = new();

        public override bool IsAcquired => false;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
    }
}
