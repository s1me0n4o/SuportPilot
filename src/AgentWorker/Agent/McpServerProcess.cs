using System.Diagnostics;

namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// A thin wrapper over <see cref="Process"/>. Stderr is drained continuously, so a full pipe cannot block the server,
/// and each line is logged at Debug under this class's category.
/// </summary>
public sealed partial class McpServerProcess : IMcpServerProcess
{
    private readonly Process _process;
    private readonly ILogger<McpServerProcess> _logger;
    private int _disposed;

    private McpServerProcess(Process process, ILogger<McpServerProcess> logger)
    {
        _process = process;
        _logger = logger;
    }

    /// <summary>Starts the process. Throws when it cannot start, for example when the command is not found.</summary>
    public static McpServerProcess Start(ProcessStartInfo startInfo, ILogger<McpServerProcess> logger)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        var process = new Process { StartInfo = startInfo };
        var wrapper = new McpServerProcess(process, logger);
        process.ErrorDataReceived += wrapper.OnErrorData;
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The McpServer process did not start.");
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }

        process.BeginErrorReadLine();
        return wrapper;
    }

    public Stream StandardInput => _process.StandardInput.BaseStream;

    public Stream StandardOutput => _process.StandardOutput.BaseStream;

    public bool HasExited => _process.HasExited;

    public void Kill()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process has already exited.
        }
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken) => _process.WaitForExitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (!HasExited)
        {
            Kill();
            await _process.WaitForExitAsync(CancellationToken.None);
        }

        _process.ErrorDataReceived -= OnErrorData;
        _process.Dispose();
    }

    private void OnErrorData(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is not null)
        {
            LogStandardError(_logger, e.Data);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "McpServer: {Line}")]
    private static partial void LogStandardError(ILogger logger, string line);
}
