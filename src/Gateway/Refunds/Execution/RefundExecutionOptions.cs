namespace SupportPilot.Gateway.Refunds.Execution;

/// <summary>
/// The <c>Refunds:Execution</c> section: the background executor of Approved refund requests. It is off unless
/// <see cref="Enabled"/> is set, so money only moves when an operator turns it on.
/// </summary>
public sealed class RefundExecutionOptions
{
    public const string SectionName = $"{RefundOptions.SectionName}:Execution";

    public const int MaxBatchSize = 100;

    public static readonly TimeSpan MinPollInterval = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxPollInterval = TimeSpan.FromHours(1);

    public static readonly TimeSpan MaxRequestTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Whether the Gateway executes Approved requests. Read once at startup.</summary>
    public bool Enabled { get; set; }

    /// <summary>The time between two polls: 1 second to 1 hour.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The most requests one poll executes: 1 to 100.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>The time one request (lock, backend call and commit) may take: more than zero, at most 5 minutes.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often a request whose backend call throws or times out is tried again, and how long apart.</summary>
    public RefundRetryOptions RetryPolicy { get; set; } = new();
}

/// <summary>
/// The <c>Refunds:Execution:RetryPolicy</c> section. Each claimed attempt is counted before the backend call; the next
/// one waits <see cref="RetryBaseDelay"/> doubled per earlier attempt, at most <see cref="RetryMaxDelay"/>. After
/// <see cref="MaxAttempts"/> attempts the request becomes DeadLettered. See <see cref="RefundRetryPolicy"/>.
/// </summary>
public sealed class RefundRetryOptions
{
    public const string SectionName = $"{RefundExecutionOptions.SectionName}:RetryPolicy";

    public const int MaxMaxAttempts = 20;

    public static readonly TimeSpan MinRetryBaseDelay = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxRetryBaseDelay = TimeSpan.FromHours(1);

    public static readonly TimeSpan MaxRetryMaxDelay = TimeSpan.FromHours(24);

    /// <summary>The attempts a request gets before it is dead-lettered: 1 to 20.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>The wait after the first attempt: 1 second to 1 hour.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The longest wait between two attempts: at least <see cref="RetryBaseDelay"/>, at most 24 hours.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromHours(1);
}
