namespace SupportPilot.Shared;

/// <summary>
/// Names of the SupportPilot services, used for telemetry and queues.
/// </summary>
public static class ServiceNames
{
    public const string Gateway = "gateway";
    public const string AgentWorker = "agent-worker";
    public const string McpServer = "mcp-server";
}
