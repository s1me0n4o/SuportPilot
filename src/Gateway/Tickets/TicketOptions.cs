namespace SupportPilot.Gateway.Tickets;

public sealed class TicketOptions
{
    public const string SectionName = "Tickets";

    /// <summary>
    /// How long one request may wait for the store and the publisher together.
    /// </summary>
    public TimeSpan DependencyTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
