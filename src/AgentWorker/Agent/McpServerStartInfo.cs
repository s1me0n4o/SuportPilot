using System.Diagnostics;

namespace SupportPilot.AgentWorker.Agent;

public static class McpServerStartInfo
{
    public const string TenantIdArgument = "--Ticket:TenantId";
    public const string RequesterIdArgument = "--Ticket:RequesterId";

    /// <summary>
    /// The start info for one McpServer process: no shell, every argument its own <see cref="ProcessStartInfo.ArgumentList"/>
    /// element (never a concatenated command line), the ticket context last, all three streams redirected and an
    /// environment that holds only <paramref name="environment"/>.
    /// </summary>
    public static ProcessStartInfo Build(
        McpServerLaunchOptions options, AgentTicketContext context, IReadOnlyDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(environment);

        var startInfo = new ProcessStartInfo
        {
            FileName = options.Command,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var argument in options.Arguments ?? [])
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add(TenantIdArgument);
        startInfo.ArgumentList.Add(context.TenantId);
        startInfo.ArgumentList.Add(RequesterIdArgument);
        startInfo.ArgumentList.Add(context.RequesterId);

        if (!string.IsNullOrWhiteSpace(options.WorkingDirectory))
        {
            startInfo.WorkingDirectory = options.WorkingDirectory;
        }

        // The child never inherits the worker's environment (model API key, connection strings).
        startInfo.Environment.Clear();
        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        return startInfo;
    }
}
