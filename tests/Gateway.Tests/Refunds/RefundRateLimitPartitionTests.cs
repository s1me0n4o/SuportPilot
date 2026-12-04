using System.Security.Claims;
using System.Threading.RateLimiting;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Gateway.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds;

public class RefundRateLimitPartitionTests
{
    private static readonly RefundRateLimitOptions RateLimit = new() { PermitLimit = 2, Window = TimeSpan.FromMinutes(1) };

    [Fact]
    public void KeyName_GetsItsOwnFixedWindowWithThePermitLimit()
    {
        var partition = RefundRateLimitPartition.For(Principal(keyName: "acme-approver"), RateLimit);

        Assert.Equal("acme-approver", partition.PartitionKey);
        using var limiter = partition.Factory(partition.PartitionKey);
        Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.False(limiter.AttemptAcquire().IsAcquired);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MissingKeyName_FailsClosedWithNoPermits(string? keyName)
    {
        var partition = RefundRateLimitPartition.For(Principal(keyName), RateLimit);

        Assert.Equal(string.Empty, partition.PartitionKey);
        using var limiter = partition.Factory(partition.PartitionKey);
        Assert.False(limiter.AttemptAcquire().IsAcquired);
        using var lease = await limiter.AcquireAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(lease.IsAcquired);
    }

    [Fact]
    public void MissingKeyName_NeverSharesAPartitionWithARealKey()
    {
        var missing = RefundRateLimitPartition.For(new ClaimsPrincipal(new ClaimsIdentity()), RateLimit);
        var named = RefundRateLimitPartition.For(Principal("acme-approver"), RateLimit);

        Assert.NotEqual(missing.PartitionKey, named.PartitionKey);
    }

    private static ClaimsPrincipal Principal(string? keyName)
    {
        var identity = new ClaimsIdentity("ApiKey");
        if (keyName is not null)
        {
            identity.AddClaim(new Claim(TenantClaims.KeyNameClaimType, keyName));
        }

        return new ClaimsPrincipal(identity);
    }
}
