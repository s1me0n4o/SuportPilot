using SupportPilot.Gateway.Refunds;
using SupportPilot.Gateway.Refunds.Execution;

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

    [Fact]
    public void ExecutionDefaults_AreOffEvery10sBatch20Timeout30s()
    {
        var execution = new RefundOptions().Execution;

        Assert.False(execution.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(10), execution.PollInterval);
        Assert.Equal(20, execution.BatchSize);
        Assert.Equal(TimeSpan.FromSeconds(30), execution.RequestTimeout);
    }

    [Theory]
    [InlineData("00:00:01", 1, "00:00:00.0000001")]
    [InlineData("01:00:00", 100, "00:05:00")]
    public void ExecutionBounds_Succeed(string pollInterval, int batchSize, string requestTimeout)
    {
        var options = Execution(TimeSpan.Parse(pollInterval), batchSize, TimeSpan.Parse(requestTimeout));

        var result = new RefundOptionsValidator().Validate(null, options);

        Assert.True(result.Succeeded, result.FailureMessage);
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
        ["poll interval under 1s"] = (Execution(pollInterval: TimeSpan.FromMilliseconds(999)), "Refunds:Execution:PollInterval must be between 00:00:01 and 01:00:00"),
        ["zero poll interval"] = (Execution(pollInterval: TimeSpan.Zero), "Refunds:Execution:PollInterval"),
        ["poll interval over an hour"] = (Execution(pollInterval: TimeSpan.FromHours(1).Add(TimeSpan.FromTicks(1))), "Refunds:Execution:PollInterval"),
        ["batch size 0"] = (Execution(batchSize: 0), "Refunds:Execution:BatchSize must be between 1 and 100"),
        ["negative batch size"] = (Execution(batchSize: -1), "Refunds:Execution:BatchSize"),
        ["batch size 101"] = (Execution(batchSize: 101), "Refunds:Execution:BatchSize must be between 1 and 100"),
        ["zero request timeout"] = (Execution(requestTimeout: TimeSpan.Zero), "Refunds:Execution:RequestTimeout must be more than zero and at most 00:05:00"),
        ["negative request timeout"] = (Execution(requestTimeout: TimeSpan.FromSeconds(-1)), "Refunds:Execution:RequestTimeout"),
        ["request timeout over 5 min"] = (Execution(requestTimeout: TimeSpan.FromMinutes(5).Add(TimeSpan.FromTicks(1))), "Refunds:Execution:RequestTimeout"),
        ["no execution"] = (new RefundOptions { Execution = null! }, "Refunds:Execution is required"),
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

    [Fact]
    public void SeveralExecutionErrors_AreAllReported()
    {
        var options = Execution(TimeSpan.Zero, 0, TimeSpan.Zero);

        Assert.Equal(3, new RefundOptionsValidator().Validate(null, options).Failures!.Count());
    }

    private static RefundOptions Thresholds(string tenantId, string currency, decimal amount) =>
        new() { SecondApprovalThresholds = new() { [tenantId] = new() { [currency] = amount } } };

    private static RefundOptions Execution(TimeSpan? pollInterval = null, int batchSize = 20, TimeSpan? requestTimeout = null) => new()
    {
        Execution = new RefundExecutionOptions
        {
            PollInterval = pollInterval ?? TimeSpan.FromSeconds(10),
            BatchSize = batchSize,
            RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30),
        },
    };

    private static RefundOptions RateLimit(int permitLimit, TimeSpan window) =>
        new() { RateLimit = new RefundRateLimitOptions { PermitLimit = permitLimit, Window = window } };
}
