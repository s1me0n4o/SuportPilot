namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// The tools the model may see. Fixed in code, so exposing a new tool (for example a write tool) to the model is a
/// reviewed code change.
/// </summary>
public static class AgentTools
{
    /// <summary>The worker-side policy search tool. It never comes from the McpServer.</summary>
    public const string SearchPolicies = "search_policies";

    /// <summary>The McpServer tools the model may see and call.</summary>
    public static readonly IReadOnlyList<string> ReadTools = ["get_order", "get_payment", "get_user_history"];

    /// <summary>Every tool the model may see: the McpServer read tools plus <see cref="SearchPolicies"/>.</summary>
    public static readonly IReadOnlyList<string> ModelTools = [.. ReadTools, SearchPolicies];

    /// <summary>True for an McpServer read tool. <see cref="SearchPolicies"/> is not one.</summary>
    public static bool IsAllowed(string? name) => name is not null && ReadTools.Contains(name, StringComparer.Ordinal);

    /// <summary>True for any tool in <see cref="ModelTools"/>.</summary>
    public static bool IsModelTool(string? name) => name is not null && ModelTools.Contains(name, StringComparer.Ordinal);
}
