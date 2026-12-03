namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// The tools the model may see. Fixed in code, so exposing a new tool (for example a write tool) to the model is a
/// reviewed code change. The McpServer session exposes <see cref="McpTools"/>: the read tools and
/// <see cref="IssueRefund"/>, which only proposes a refund for a human to approve.
/// </summary>
public static class AgentTools
{
    /// <summary>The worker-side policy search tool. It never comes from the McpServer.</summary>
    public const string SearchPolicies = "search_policies";

    /// <summary>The McpServer write tool that proposes a refund for a human to approve. It never moves money.</summary>
    public const string IssueRefund = "issue_refund";

    /// <summary>The McpServer read tools.</summary>
    public static readonly IReadOnlyList<string> ReadTools = ["get_order", "get_payment", "get_user_history"];

    /// <summary>The McpServer tools the model may see and call: the read tools plus <see cref="IssueRefund"/>.</summary>
    public static readonly IReadOnlyList<string> McpTools = [.. ReadTools, IssueRefund];

    /// <summary>Every tool the model may see: the McpServer tools plus <see cref="SearchPolicies"/>.</summary>
    public static readonly IReadOnlyList<string> ModelTools = [.. McpTools, SearchPolicies];

    /// <summary>True for a tool in <see cref="McpTools"/>. <see cref="SearchPolicies"/> is not one.</summary>
    public static bool IsAllowed(string? name) => name is not null && McpTools.Contains(name, StringComparer.Ordinal);

    /// <summary>True for any tool in <see cref="ModelTools"/>.</summary>
    public static bool IsModelTool(string? name) => name is not null && ModelTools.Contains(name, StringComparer.Ordinal);
}
