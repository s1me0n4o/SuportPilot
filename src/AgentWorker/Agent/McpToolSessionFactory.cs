using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// Launches one McpServer process per ticket and connects an MCP client over its stdio. Starting, the initialize
/// handshake and <c>tools/list</c> run under <see cref="AgentOptions.McpStartupTimeout"/>; on any failure the process
/// is killed and the exception propagates.
/// </summary>
public sealed partial class McpToolSessionFactory : IToolSessionFactory
{
    public static readonly TimeSpan DefaultProcessExitWait = TimeSpan.FromSeconds(5);

    private readonly IMcpServerProcessLauncher _launcher;
    private readonly AgentOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<McpToolSessionFactory> _logger;
    private readonly TimeSpan _processExitWait;

    public McpToolSessionFactory(IMcpServerProcessLauncher launcher, IOptions<AgentOptions> options, ILoggerFactory loggerFactory)
        : this(launcher, options, loggerFactory, DefaultProcessExitWait)
    {
    }

    /// <param name="processExitWait">How long a disposed session waits for the process to exit before killing it.</param>
    public McpToolSessionFactory(
        IMcpServerProcessLauncher launcher, IOptions<AgentOptions> options, ILoggerFactory loggerFactory, TimeSpan processExitWait)
    {
        _launcher = launcher;
        _options = options.Value;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<McpToolSessionFactory>();
        _processExitWait = processExitWait;
    }

    public async Task<IToolSession> StartAsync(AgentTicketContext context, CancellationToken cancellationToken)
    {
        var process = _launcher.Start(context);
        McpClient? client = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.McpStartupTimeout);
        try
        {
            // The SDK gets no logger: its trace logs carry raw protocol messages, which include tool arguments,
            // tool results and server error messages.
            client = await McpClient.CreateAsync(
                new StreamClientTransport(process.StandardInput, process.StandardOutput),
                new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = "SupportPilot.AgentWorker", Version = "1.0.0" },
                    InitializationTimeout = _options.McpStartupTimeout,
                },
                loggerFactory: null,
                timeout.Token);
            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);

            return new McpToolSession(
                client, process, tools, _options.ToolCallTimeout, _processExitWait, _loggerFactory.CreateLogger<McpToolSession>());
        }
        catch (Exception exception)
        {
            await StopAsync(client, process);
            if (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                LogStartupTimeout(_logger);
                throw new TimeoutException("The McpServer did not complete its startup in time.", exception);
            }

            throw;
        }
    }

    private static async Task StopAsync(McpClient? client, IMcpServerProcess process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }

            if (client is not null)
            {
                await client.DisposeAsync();
            }
        }
        finally
        {
            await process.DisposeAsync();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The McpServer did not complete its startup in time; the process was killed")]
    private static partial void LogStartupTimeout(ILogger logger);
}
