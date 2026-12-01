namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// A running McpServer process: the MCP client writes to <see cref="StandardInput"/> and reads <see cref="StandardOutput"/>.
/// Disposing kills the process when it is still running.
/// </summary>
public interface IMcpServerProcess : IAsyncDisposable
{
    Stream StandardInput { get; }

    Stream StandardOutput { get; }

    bool HasExited { get; }

    /// <summary>Kills the process and its entire process tree.</summary>
    void Kill();

    Task WaitForExitAsync(CancellationToken cancellationToken);
}
