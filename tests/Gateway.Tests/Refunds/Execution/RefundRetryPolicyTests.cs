using SupportPilot.Gateway.Refunds.Execution;

namespace SupportPilot.Gateway.Tests.Refunds.Execution;

public class RefundRetryPolicyTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T10:15:00Z");

    [Theory]
    [InlineData(1, "00:01:00")]
    [InlineData(2, "00:02:00")]
    [InlineData(3, "00:04:00")]
    [InlineData(6, "00:32:00")]
    [InlineData(7, "01:00:00")]
    [InlineData(20, "01:00:00")]
    [InlineData(63, "01:00:00")]
    [InlineData(64, "01:00:00")]
    [InlineData(1000, "01:00:00")]
    [InlineData(int.MaxValue, "01:00:00")]
    public void NextAttemptAt_DoublesFromBaseAndCapsAtMax(int attempt, string expectedDelay)
    {
        var policy = new RefundRetryPolicy(5, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

        Assert.Equal(Now + TimeSpan.Parse(expectedDelay), policy.NextAttemptAt(Now, attempt));
    }

    [Theory]
    [InlineData(1, "00:00:01")]
    [InlineData(2, "00:00:01")]
    [InlineData(1000, "00:00:01")]
    public void NextAttemptAt_BaseEqualToMax_IsConstant(int attempt, string expectedDelay)
    {
        var policy = new RefundRetryPolicy(1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        Assert.Equal(Now + TimeSpan.Parse(expectedDelay), policy.NextAttemptAt(Now, attempt));
    }

    [Fact]
    public void NextAttemptAt_LargestSettings_DoNotOverflow()
    {
        var policy = new RefundRetryPolicy(20, TimeSpan.FromHours(1), TimeSpan.FromHours(24));

        Assert.Equal(Now.AddHours(16), policy.NextAttemptAt(Now, 5));
        Assert.Equal(Now.AddHours(24), policy.NextAttemptAt(Now, 6));
        Assert.Equal(Now.AddHours(24), policy.NextAttemptAt(Now, 1000));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void NextAttemptAt_AttemptBelowOne_Throws(int attempt)
    {
        var policy = new RefundRetryPolicy(5, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

        Assert.Throws<ArgumentOutOfRangeException>(() => policy.NextAttemptAt(Now, attempt));
    }

    [Fact]
    public void From_CopiesTheOptions()
    {
        var options = new RefundRetryOptions { MaxAttempts = 7, RetryBaseDelay = TimeSpan.FromSeconds(30), RetryMaxDelay = TimeSpan.FromMinutes(10) };

        Assert.Equal(new RefundRetryPolicy(7, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10)), RefundRetryPolicy.From(options));
        Assert.Throws<ArgumentNullException>(() => RefundRetryPolicy.From(null!));
    }
}
