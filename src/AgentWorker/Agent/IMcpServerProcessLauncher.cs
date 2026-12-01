namespace SupportPilot.AgentWorker.Agent;

public interface IMcpServerProcessLauncher
{
    /// <summary>
    /// Validates the context and starts one McpServer process for it. Throws when the context is invalid (before any
    /// process starts) or the process cannot start.
    /// </summary>
    IMcpServerProcess Start(AgentTicketContext context);
}
