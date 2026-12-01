using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// Starts the configured McpServer with the ticket context as separate arguments and the minimal environment.
/// No shell is involved. A start failure throws, so the queue retries the ticket.
/// </summary>
public sealed class McpServerProcessLauncher : IMcpServerProcessLauncher
{
    private readonly McpServerLaunchOptions _options;
    private readonly Func<IReadOnlyDictionary<string, string?>> _environment;
    private readonly Func<ProcessStartInfo, IMcpServerProcess> _start;

    public McpServerProcessLauncher(IOptions<McpServerLaunchOptions> options, ILoggerFactory loggerFactory)
        : this(
            options,
            McpServerEnvironment.Default,
            startInfo => McpServerProcess.Start(startInfo, loggerFactory.CreateLogger<McpServerProcess>()))
    {
    }

    /// <summary>Tests pass their own environment and start function.</summary>
    public McpServerProcessLauncher(
        IOptions<McpServerLaunchOptions> options,
        Func<IReadOnlyDictionary<string, string?>> environment,
        Func<ProcessStartInfo, IMcpServerProcess> start)
    {
        _options = options.Value;
        _environment = environment;
        _start = start;
    }

    public IMcpServerProcess Start(AgentTicketContext context)
    {
        AgentTicketContext.Validate(context);
        return _start(McpServerStartInfo.Build(_options, context, _environment()));
    }
}
