namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// The McpServer tools the model may see. Fixed in code, so exposing a new tool (for example a write tool) to the
/// model is a reviewed code change.
/// </summary>
public static class AgentTools
{
    public static readonly IReadOnlyList<string> ReadTools = ["get_order", "get_payment", "get_user_history"];

    public static bool IsAllowed(string? name) => name is not null && ReadTools.Contains(name, StringComparer.Ordinal);
}
