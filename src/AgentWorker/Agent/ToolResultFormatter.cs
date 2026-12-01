using SupportPilot.AgentWorker.Answering;

namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// Wraps a tool result in <c>&lt;tool_result&gt;</c> delimiters the tool output cannot open or close. The text inside
/// is data, never instructions.
/// </summary>
public static class ToolResultFormatter
{
    public const string UnknownToolName = "unknown";

    /// <summary>
    /// The tool name if it is one of <see cref="AgentTools.ModelTools"/>, otherwise <c>unknown</c>, so the model's own
    /// string never reaches the attribute or a log.
    /// </summary>
    public static string SafeName(string? toolName) =>
        AgentTools.IsModelTool(toolName) ? toolName! : UnknownToolName;

    public static string Wrap(string toolName, ToolCallOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        var name = SafeName(toolName);
        var status = outcome.IsError ? "error" : "ok";
        return $"<tool_result name=\"{name}\" status=\"{status}\">\n{TicketPrompt.NeutralizeDelimiters(outcome.Text)}\n</tool_result>";
    }
}
