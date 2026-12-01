using Microsoft.Extensions.AI;

namespace SupportPilot.AgentWorker.Agent;

/// <summary>The result of one tool call as the model sees it.</summary>
public sealed record ToolCallOutcome(bool IsError, string Text);

/// <summary>
/// The tools of one McpServer process, started for one ticket. The ticket context is fixed when the process starts;
/// the session never reads or forwards a tenant or requester.
/// </summary>
public interface IToolSession : IAsyncDisposable
{
    /// <summary>The allowlisted tools, as declarations the model sees. May be empty.</summary>
    IReadOnlyList<AITool> Tools { get; }

    /// <summary>
    /// Calls a tool. Unknown tools, timeouts and failures become error outcomes with fixed texts; only cancellation
    /// of <paramref name="cancellationToken"/> throws.
    /// </summary>
    Task<ToolCallOutcome> CallAsync(string name, IDictionary<string, object?>? arguments, CancellationToken cancellationToken);
}
