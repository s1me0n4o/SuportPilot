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
}
