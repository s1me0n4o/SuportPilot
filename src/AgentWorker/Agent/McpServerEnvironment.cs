using ModelContextProtocol.Client;

namespace SupportPilot.AgentWorker.Agent;

/// <summary>The minimal environment an McpServer process gets.</summary>
public static class McpServerEnvironment
{
    public const string DotnetRootVariable = "DOTNET_ROOT";

    /// <summary>
    /// The MCP SDK's curated set of variables a child process needs to start (PATH, system folders and the like), plus
    /// <c>DOTNET_ROOT</c> when the worker has it. Nothing else: no <c>Model__*</c>, <c>Retrieval__*</c>, <c>ConnectionStrings__*</c>,
    /// <c>ApiKeys__*</c> or <c>Ticket__*</c> variable reaches the child. <see cref="McpServerStartInfo.Build"/> adds the one
    /// read-only <c>ConnectionStrings__Marketplace</c> on top.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> Default()
    {
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        var dotnetRoot = Environment.GetEnvironmentVariable(DotnetRootVariable);
        if (!string.IsNullOrEmpty(dotnetRoot))
        {
            environment[DotnetRootVariable] = dotnetRoot;
        }

        return environment;
    }
}
