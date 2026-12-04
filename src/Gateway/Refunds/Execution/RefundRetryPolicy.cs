namespace SupportPilot.Gateway.Refunds.Execution;

/// <summary>
/// The executor's retry schedule, from <see cref="RefundRetryOptions"/>: a request gets <see cref="MaxAttempts"/>
/// attempts, and after attempt <c>n</c> it is not tried again before <see cref="NextAttemptAt"/>.
/// </summary>
public sealed record RefundRetryPolicy(int MaxAttempts, TimeSpan RetryBaseDelay, TimeSpan RetryMaxDelay)
{
    public static RefundRetryPolicy From(RefundRetryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new RefundRetryPolicy(options.MaxAttempts, options.RetryBaseDelay, options.RetryMaxDelay);
    }

    /// <summary>
    /// <paramref name="now"/> plus <c>min(RetryBaseDelay * 2^(attempt - 1), RetryMaxDelay)</c>, computed without
    /// overflow for any attempt. An attempt below 1 throws <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    public DateTimeOffset NextAttemptAt(DateTimeOffset now, int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

        var doublings = attempt - 1;
        var baseTicks = Math.Max(RetryBaseDelay.Ticks, 0);
        var maxTicks = Math.Max(RetryMaxDelay.Ticks, 0);

        // baseTicks << doublings stays within maxTicks (so cannot overflow) exactly when baseTicks <= maxTicks >> doublings.
        var delayTicks = baseTicks == 0 ? 0
            : doublings >= 63 || baseTicks > maxTicks >> doublings ? maxTicks
            : baseTicks << doublings;
        return now + TimeSpan.FromTicks(delayTicks);
    }
}
