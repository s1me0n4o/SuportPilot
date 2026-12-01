using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using SupportPilot.McpServer.Context;

namespace SupportPilot.McpServer.Tests;

public class McpServerHostTests
{
    private static readonly string[] Args = ["--Ticket:TenantId", "acme", "--Ticket:RequesterId", "usr-1001"];

    [Fact]
    public void ConsoleLogging_GoesToStandardError()
    {
        // Built but not run: running would start the stdio loop.
        using var host = McpServerHost.CreateBuilder(Args).Build();

        var options = host.Services.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>().CurrentValue;

        Assert.Equal(LogLevel.Trace, options.LogToStandardErrorThreshold);
    }

    [Fact]
    public void CommandLineArgs_SetTheTicketContext()
    {
        using var host = McpServerHost.CreateBuilder(Args).Build();

        Assert.Equal(new TicketContext("acme", "usr-1001"), host.Services.GetRequiredService<TicketContext>());
    }
}
