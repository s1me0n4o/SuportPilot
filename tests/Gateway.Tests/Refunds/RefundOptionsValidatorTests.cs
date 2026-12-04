using SupportPilot.Gateway.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds;

public class RefundOptionsValidatorTests
{
    [Fact]
    public void EmptyConfig_Succeeds()
    {
        var result = new RefundOptionsValidator().Validate(null, new RefundOptions());

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void ValidConfig_Succeeds()
    {
        var options = new RefundOptions
        {
            SecondApprovalThresholds = new()
            {
                ["acme"] = new() { ["USD"] = 500m, ["EUR"] = 0.01m },
                ["other-tenant"] = new() { ["JPY"] = 100_000m },
            },
            RateLimit = new RefundRateLimitOptions { PermitLimit = 10_000, Window = TimeSpan.FromHours(1) },
        };

        var result = new RefundOptionsValidator().Validate(null, options);

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void SmallestRateLimit_Succeeds()
    {
        var options = new RefundOptions { RateLimit = new RefundRateLimitOptions { PermitLimit = 1, Window = TimeSpan.FromTicks(1) } };

        Assert.True(new RefundOptionsValidator().Validate(null, options).Succeeded);
    }

    // Keyed by description so the theory data stays serializable.
    private static readonly Dictionary<string, (RefundOptions Options, string ExpectedMessage)> InvalidConfigs = new()
    {
        ["uppercase tenant"] = (Thresholds("ACME", "USD", 100m), "Refunds:SecondApprovalThresholds:ACME: the tenant must be a lowercase slug"),
        ["path tenant"] = (Thresholds("../x", "USD", 100m), "Refunds:SecondApprovalThresholds:../x: the tenant"),
        ["empty tenant"] = (Thresholds("", "USD", 100m), "the tenant must be a lowercase slug"),
        ["lowercase currency"] = (Thresholds("acme", "usd", 100m), "Refunds:SecondApprovalThresholds:acme:usd: the currency must be three uppercase letters"),
        ["4-letter currency"] = (Thresholds("acme", "USDT", 100m), "Refunds:SecondApprovalThresholds:acme:USDT: the currency"),
        ["2-letter currency"] = (Thresholds("acme", "US", 100m), "the currency must be three uppercase letters"),
        ["currency with newline"] = (Thresholds("acme", "USD\n", 100m), "the currency must be three uppercase letters"),
        ["zero amount"] = (Thresholds("acme", "USD", 0m), "Refunds:SecondApprovalThresholds:acme:USD: the amount must be greater than zero"),
        ["negative amount"] = (Thresholds("acme", "USD", -1m), "the amount must be greater than zero"),
        ["permit limit 0"] = (RateLimit(0, TimeSpan.FromMinutes(1)), "Refunds:RateLimit:PermitLimit must be between 1 and 10000"),
        ["negative permit limit"] = (RateLimit(-5, TimeSpan.FromMinutes(1)), "Refunds:RateLimit:PermitLimit"),
        ["permit limit 10001"] = (RateLimit(10_001, TimeSpan.FromMinutes(1)), "Refunds:RateLimit:PermitLimit must be between 1 and 10000"),
        ["zero window"] = (RateLimit(60, TimeSpan.Zero), "Refunds:RateLimit:Window must be more than zero and at most 01:00:00"),
        ["negative window"] = (RateLimit(60, TimeSpan.FromSeconds(-1)), "Refunds:RateLimit:Window"),
        ["window over an hour"] = (RateLimit(60, TimeSpan.FromHours(1).Add(TimeSpan.FromTicks(1))), "Refunds:RateLimit:Window"),
        ["no rate limit"] = (new RefundOptions { RateLimit = null! }, "Refunds:RateLimit is required"),
    };

    public static TheoryData<string> InvalidConfigNames => new(InvalidConfigs.Keys);

    [Theory]
    [MemberData(nameof(InvalidConfigNames))]
    public void InvalidConfig_Fails(string description)
    {
        var (options, expectedMessage) = InvalidConfigs[description];

        var result = new RefundOptionsValidator().Validate(null, options);

        Assert.True(result.Failed, description);
        Assert.Contains(expectedMessage, result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void SeveralErrors_AreAllReported()
    {
        var options = Thresholds("ACME", "usd", 0m);
        options.RateLimit.PermitLimit = 0;

        Assert.Equal(4, new RefundOptionsValidator().Validate(null, options).Failures!.Count());
    }

    private static RefundOptions Thresholds(string tenantId, string currency, decimal amount) =>
        new() { SecondApprovalThresholds = new() { [tenantId] = new() { [currency] = amount } } };

    private static RefundOptions RateLimit(int permitLimit, TimeSpan window) =>
        new() { RateLimit = new RefundRateLimitOptions { PermitLimit = permitLimit, Window = window } };
}
