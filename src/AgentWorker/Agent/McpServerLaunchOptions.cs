namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// How the worker launches the McpServer process (section <c>McpServer</c>). The ticket context is never part of this
/// configuration: the launcher appends it from the stored ticket.
/// </summary>
public sealed class McpServerLaunchOptions
{
    public const string SectionName = "McpServer";

    /// <summary>The executable path or name, for example <c>dotnet</c> or the full path to the McpServer executable.</summary>
    public string? Command { get; set; }

    /// <summary>
    /// The base arguments, for example the path to the McpServer dll. Null by default (not an initialized array)
    /// because the configuration binder appends configured items to an existing array.
    /// </summary>
    public string[]? Arguments { get; set; }

    public string? WorkingDirectory { get; set; }

    /// <summary>
    /// The McpServer's read-only connection string to the shared refund ledger: a login in the
    /// <c>supportpilot_marketplace_reader</c> role, never the worker's own <c>ConnectionStrings:Postgres</c> user outside
    /// Development. It reaches the child only as the <c>ConnectionStrings__Marketplace</c> environment variable, never
    /// on its command line.
    /// </summary>
    public string? MarketplaceConnectionString { get; set; }
}
