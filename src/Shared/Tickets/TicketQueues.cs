namespace SupportPilot.Shared.Tickets;

/// <summary>
/// RabbitMQ queue names for the ticket flow.
/// </summary>
public static class TicketQueues
{
    public const string Submitted = "supportpilot.tickets.submitted";

    /// <summary>
    /// Durable queue for messages the AgentWorker gave up on (invalid, or out of attempts).
    /// </summary>
    public const string DeadLetter = Submitted + ".dead-letter";
}
