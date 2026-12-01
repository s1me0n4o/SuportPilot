using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

public interface ITicketAnswerer
{
    /// <summary>
    /// Returns the model's answer to the ticket. Throws when the model fails, times out or answers
    /// with nothing.
    /// </summary>
    Task<string> AnswerAsync(TicketSubmitted ticket, CancellationToken cancellationToken);
}
