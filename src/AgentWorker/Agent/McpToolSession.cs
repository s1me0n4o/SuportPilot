using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// An MCP client session over one McpServer process. Only tools in <see cref="AgentTools.McpTools"/> are exposed and
/// callable; any other listed tool is dropped with a warning. Tool failures become fixed texts; their messages are
/// never logged or passed on.
/// </summary>
public sealed partial class McpToolSession : IToolSession
{
    public const string UnknownToolText = "Unknown tool.";
    public const string TimedOutText = "The tool did not respond in time.";
    public const string FailedText = "The tool failed.";

    private readonly McpClient _client;
    private readonly IMcpServerProcess _process;
    private readonly TimeSpan _toolCallTimeout;
    private readonly TimeSpan _processExitWait;
    private readonly ILogger<McpToolSession> _logger;
    private readonly HashSet<string> _exposed;
    private int _disposed;

    public McpToolSession(
        McpClient client,
        IMcpServerProcess process,
        IEnumerable<McpClientTool> listedTools,
        TimeSpan toolCallTimeout,
        TimeSpan processExitWait,
        ILogger<McpToolSession> logger)
    {
        _client = client;
        _process = process;
        _toolCallTimeout = toolCallTimeout;
        _processExitWait = processExitWait;
        _logger = logger;

        var tools = new List<AITool>();
        _exposed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in listedTools)
        {
            if (!AgentTools.IsAllowed(tool.Name))
            {
                LogToolNotAllowed(_logger, tool.Name);
                continue;
            }

            if (_exposed.Add(tool.Name))
            {
                // A declaration only: nothing can invoke the tool except CallAsync.
                tools.Add(tool.AsDeclarationOnly());
            }
        }

        Tools = tools;
    }

    public IReadOnlyList<AITool> Tools { get; }

    public async Task<ToolCallOutcome> CallAsync(
        string name, IDictionary<string, object?>? arguments, CancellationToken cancellationToken)
    {
        if (!_exposed.Contains(name))
        {
            return new ToolCallOutcome(true, UnknownToolText);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_toolCallTimeout);
        try
        {
            var result = await _client.CallToolAsync(
                name,
                arguments is null ? null : new Dictionary<string, object?>(arguments),
                cancellationToken: timeout.Token);
            var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
            return new ToolCallOutcome(result.IsError == true, text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            LogToolTimedOut(_logger, name);
            return new ToolCallOutcome(true, TimedOutText);
        }
        catch (Exception exception)
        {
            LogToolFailed(_logger, name, exception.GetType().Name);
            return new ToolCallOutcome(true, FailedText);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _client.DisposeAsync();
        }
        finally
        {
            // End of input tells a well-behaved server to exit.
            try
            {
                await _process.StandardInput.DisposeAsync();
            }
            catch (IOException)
            {
                // The pipe is already closed.
            }

            try
            {
                using var wait = new CancellationTokenSource(_processExitWait);
                await _process.WaitForExitAsync(wait.Token);
            }
            catch (OperationCanceledException)
            {
                LogProcessKilled(_logger);
                _process.Kill();
                await _process.WaitForExitAsync(CancellationToken.None);
            }

            await _process.DisposeAsync();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The McpServer lists tool {ToolName}, which is not allowlisted; it is not exposed to the model")]
    private static partial void LogToolNotAllowed(ILogger logger, string toolName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool {ToolName} did not respond in time")]
    private static partial void LogToolTimedOut(ILogger logger, string toolName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool {ToolName} failed with {ExceptionType}")]
    private static partial void LogToolFailed(ILogger logger, string toolName, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The McpServer did not exit after the session closed; the process was killed")]
    private static partial void LogProcessKilled(ILogger logger);
}
