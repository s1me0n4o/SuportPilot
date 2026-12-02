using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

public interface IAgentRunner
{
    /// <summary>
    /// Runs the agent loop on the ticket and returns what it did. Throws when the model fails, times out or answers
    /// with nothing, or when the tool session cannot start.
    /// </summary>
    Task<AgentRunResult> RunAsync(TicketSubmitted ticket, CancellationToken cancellationToken);
}
