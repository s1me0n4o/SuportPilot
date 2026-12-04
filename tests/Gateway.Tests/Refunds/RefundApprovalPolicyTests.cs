using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds;

public class RefundApprovalPolicyTests
{
    private static readonly RefundApprovalPolicy Policy = new(Options.Create(new RefundOptions
    {
        SecondApprovalThresholds = new()
        {
            ["acme"] = new() { ["USD"] = 500m, ["EUR"] = 400m },
        },
    }));

    [Theory]
    [InlineData("other-tenant", "USD", 1_000_000)]
    [InlineData("other-tenant", "JPY", 1)]
    public void TenantWithoutThresholds_NeedsOneApproval(string tenantId, string currency, decimal amount)
    {
        Assert.Equal(1, Policy.RequiredApprovals(tenantId, currency, amount));
    }

    [Theory]
    [InlineData("USD", 0.01, 1)]
    [InlineData("USD", 499.99, 1)]
    [InlineData("USD", 500, 1)]
    [InlineData("USD", 500.01, 2)]
    [InlineData("USD", 10_000, 2)]
    [InlineData("EUR", 400, 1)]
    [InlineData("EUR", 400.01, 2)]
    public void ConfiguredCurrency_NeedsTwoApprovalsStrictlyAboveTheThreshold(string currency, decimal amount, int expected)
    {
        Assert.Equal(expected, Policy.RequiredApprovals("acme", currency, amount));
    }

    [Theory]
    [InlineData("GBP", 0.01)]
    [InlineData("JPY", 1_000_000)]
    [InlineData("usd", 1)]
    public void UnconfiguredCurrency_OfATenantWithThresholds_NeedsTwoApprovals(string currency, decimal amount)
    {
        Assert.Equal(2, Policy.RequiredApprovals("acme", currency, amount));
    }

    [Fact]
    public void NoThresholdsAtAll_NeedsOneApproval()
    {
        var policy = new RefundApprovalPolicy(Options.Create(new RefundOptions()));

        Assert.Equal(1, policy.RequiredApprovals("acme", "USD", 1_000_000m));
    }

    [Fact]
    public void TenantKey_IsMatchedExactly()
    {
        // Tenant ids are lowercase slugs; "ACME" is not the configured tenant.
        Assert.Equal(1, Policy.RequiredApprovals("ACME", "USD", 1_000_000m));
    }
}
