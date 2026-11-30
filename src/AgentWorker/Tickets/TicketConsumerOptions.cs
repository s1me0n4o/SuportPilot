namespace SupportPilot.AgentWorker.Tickets;

public sealed class TicketConsumerOptions
{
    public const string SectionName = "TicketConsumer";
    public const int MaxRetryDelays = 10;

    public static readonly IReadOnlyList<TimeSpan> DefaultRetryDelays =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(24);

    /// <summary>
    /// The delay before each retry. Null by default (not an initialized array) because the
    /// configuration binder appends configured items to an existing array.
    /// </summary>
    public TimeSpan[]? RetryDelays { get; set; }

    /// <summary>
    /// The limit for one handler call.
    /// </summary>
    public TimeSpan HandlerTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The limit for one confirmed publish to a retry or dead-letter queue.
    /// </summary>
    public TimeSpan PublishTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The wait between failed initial connection attempts.
    /// </summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(5);

    public IReadOnlyList<TimeSpan> EffectiveRetryDelays =>
        RetryDelays is { Length: > 0 } ? RetryDelays : DefaultRetryDelays;

    /// <summary>
    /// Total handler attempts: the first delivery plus one per retry delay.
    /// </summary>
    public int MaxAttempts => EffectiveRetryDelays.Count + 1;
}
