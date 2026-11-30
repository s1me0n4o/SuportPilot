namespace SupportPilot.Gateway.Tickets;

public sealed class TicketOptions
{
    public const string SectionName = "Tickets";

    /// <summary>
    /// How long one request may wait for the store and the publisher together.
    /// </summary>
    public TimeSpan DependencyTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The largest POST /tickets request body, in bytes. The 64 KB default fits a ticket at the
    /// field limits even when every character is JSON-escaped (\uXXXX, 6 bytes each).
    /// </summary>
    public long MaxRequestBodySize { get; set; } = 64 * 1024;
}
