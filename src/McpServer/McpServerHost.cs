using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SupportPilot.McpServer.Context;

namespace SupportPilot.McpServer;

public static class McpServerHost
{
    /// <summary>
    /// The host <c>Program</c> runs: the stdio MCP server, with every log line on stderr because stdout carries the
    /// protocol.
    /// </summary>
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddSupportPilotMcpServer(builder.Configuration);
        return builder;
    }
}
