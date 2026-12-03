using SupportPilot.AgentWorker.Refunds;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>The answer to a ticket and the refund proposal it waits on (null when nothing was proposed).</summary>
public sealed record TicketAnswer(string Text, RefundProposal? RefundProposal);

public interface ITicketAnswerer
{
    /// <summary>
    /// Returns the answer to the ticket and any refund proposal. Throws when the model fails, times out or answers
    /// with nothing.
    /// </summary>
    Task<TicketAnswer> AnswerAsync(TicketSubmitted ticket, CancellationToken cancellationToken);
}
