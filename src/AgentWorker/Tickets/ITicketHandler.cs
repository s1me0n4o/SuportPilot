using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tickets;

/// <summary>
/// Processes one submitted ticket. Throwing means the attempt failed and the message is retried
/// or dead-lettered. Delivery is at-least-once: implementations must tolerate the same ticket
/// being delivered more than once.
/// </summary>
public interface ITicketHandler
{
    Task HandleAsync(TicketSubmitted ticket, CancellationToken cancellationToken);
}
