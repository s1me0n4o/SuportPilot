using SupportPilot.AgentWorker.Refunds;
using SupportPilot.AgentWorker.Retrieval;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>One tool call the model requested, with its arguments as the model sent them.</summary>
public sealed record AgentToolCall(string Name, IReadOnlyDictionary<string, object?> Arguments);

/// <summary>
/// What one agent run on a ticket produced: the final answer (the hand-off answer when the run handed off, the fixed
/// refund-pending answer when it proposed a refund), every tool call the model requested in order, the chunks the
/// answer cites (in id order), the hand-off reason (null when the run answered) and the refund proposal (set only
/// when an <c>issue_refund</c> call returned a valid proposal and ended the run).
/// </summary>
public sealed record AgentRunResult(
    string Answer,
    IReadOnlyList<AgentToolCall> ToolCalls,
    IReadOnlyList<PolicyChunk> Citations,
    string? HandOffReason,
    RefundProposal? RefundProposal = null);
