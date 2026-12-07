using System.Diagnostics;

namespace SupportPilot.AgentWorker.Agent;

public static class McpServerStartInfo
{
    /// <summary>
    /// Appended after the configured arguments and before the ticket context. It carries its own value, so it binds
    /// harmlessly on its own, or a configured switch left without a value (<c>--Foo</c>) takes it as that value. Either
    /// way the ticket context that follows is always parsed as its own key/value pairs, never swallowed.
    /// </summary>
    public const string ArgumentsEndArgument = "--SupportPilot:ArgumentsEnd=1";

    public const string TenantIdArgument = "--Ticket:TenantId";
    public const string RequesterIdArgument = "--Ticket:RequesterId";
    public const string MarketplaceConnectionStringVariable = "ConnectionStrings__Marketplace";

    /// <summary>
    /// The start info for one McpServer process: no shell, every argument its own <see cref="ProcessStartInfo.ArgumentList"/>
    /// element (never a concatenated command line), <see cref="ArgumentsEndArgument"/> and then the ticket context last, all three streams redirected and an
    /// environment that holds only <paramref name="environment"/> plus <see cref="MarketplaceConnectionStringVariable"/>
    /// (the configured <see cref="McpServerLaunchOptions.MarketplaceConnectionString"/>, when there is one).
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

        startInfo.ArgumentList.Add(ArgumentsEndArgument);
        startInfo.ArgumentList.Add(TenantIdArgument);
        startInfo.ArgumentList.Add(context.TenantId);
        startInfo.ArgumentList.Add(RequesterIdArgument);
        startInfo.ArgumentList.Add(context.RequesterId);

        if (!string.IsNullOrWhiteSpace(options.WorkingDirectory))
        {
            startInfo.WorkingDirectory = options.WorkingDirectory;
        }

        // The child never inherits the worker's environment (model API key, the worker's own connection strings).
        startInfo.Environment.Clear();
        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        // Its one read-only credential goes in the environment, never in ArgumentList, where any local user could read it.
        if (!string.IsNullOrEmpty(options.MarketplaceConnectionString))
        {
            startInfo.Environment[MarketplaceConnectionStringVariable] = options.MarketplaceConnectionString;
        }

        return startInfo;
    }
}
