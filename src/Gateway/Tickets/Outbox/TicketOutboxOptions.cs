namespace SupportPilot.Gateway.Tickets.Outbox;

/// <summary>
/// The <c>Tickets:Outbox</c> section: the background relay that publishes every stored Pending ticket whose
/// <c>published_at</c> is still NULL (the inline publish of <c>POST /tickets</c> failed, timed out or was not marked).
/// </summary>
public sealed class TicketOutboxOptions
{
    public const string SectionName = $"{TicketOptions.SectionName}:Outbox";

    public const int MaxBatchSize = 500;

    public static readonly TimeSpan MinPollInterval = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxPollInterval = TimeSpan.FromHours(1);

    /// <summary>Whether the Gateway runs the relay. Read once at startup.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The time between two polls: 1 second to 1 hour.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The most tickets one poll claims and publishes: 1 to 500.</summary>
    public int BatchSize { get; set; } = 50;
}
