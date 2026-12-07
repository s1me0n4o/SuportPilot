using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Agent;

namespace SupportPilot.AgentWorker.Tests.Agent;

public class McpServerProcessLauncherTests
{
    private static readonly IReadOnlyDictionary<string, string?> NoEnvironment = new Dictionary<string, string?>();

    public static TheoryData<string, string> InvalidContexts => new()
    {
        { "Acme", "usr-1001" },
        { "-acme", "usr-1001" },
        { "acme\n", "usr-1001" },
        { "acme globex", "usr-1001" },
        { "", "usr-1001" },
        { "acme", "" },
        { "acme", "usr 1" },
        { "acme", "usr-1\n" },
        { "acme", new string('u', 101) },
    };

    [Theory]
    [MemberData(nameof(InvalidContexts))]
    public void Start_InvalidContext_ThrowsWithoutStarting(string tenantId, string requesterId)
    {
        var starts = new List<ProcessStartInfo>();
        var launcher = new McpServerProcessLauncher(
            Options.Create(new McpServerLaunchOptions { Command = "dotnet" }),
            () => NoEnvironment,
            startInfo =>
            {
                starts.Add(startInfo);
                return new FakeMcpServerProcess(Stream.Null, Stream.Null);
            });

        var exception = Assert.Throws<InvalidOperationException>(() => launcher.Start(new AgentTicketContext(tenantId, requesterId)));

        Assert.Empty(starts);
        if (tenantId.Length > 0)
        {
            Assert.DoesNotContain(tenantId.Trim(), exception.Message);
        }

        if (requesterId.Length > 0)
        {
            Assert.DoesNotContain(requesterId.Trim(), exception.Message);
        }
    }

    [Theory]
    [InlineData("acme", "usr-1001")]
    [InlineData("0", "a")]
    [InlineData("tenant-with-63-chars-abcdefghijklmnopqrstuvwxyz-0123456789-abcd", "user.name_1@example.com:x-y")]
    public void Start_ValidContext_StartsWithTheBuiltStartInfo(string tenantId, string requesterId)
    {
        var starts = new List<ProcessStartInfo>();
        var environment = new Dictionary<string, string?> { ["PATH"] = "/bin" };
        var process = new FakeMcpServerProcess(Stream.Null, Stream.Null);
        var launcher = new McpServerProcessLauncher(
            Options.Create(new McpServerLaunchOptions { Command = "dotnet", Arguments = ["McpServer.dll"] }),
            () => environment,
            startInfo =>
            {
                starts.Add(startInfo);
                return process;
            });

        Assert.Same(process, launcher.Start(new AgentTicketContext(tenantId, requesterId)));

        var started = Assert.Single(starts);
        Assert.False(started.UseShellExecute);
        Assert.Equal(["McpServer.dll", "--SupportPilot:ArgumentsEnd=1", "--Ticket:TenantId", tenantId, "--Ticket:RequesterId", requesterId], started.ArgumentList);
        Assert.Equal(environment, started.Environment.ToDictionary(pair => pair.Key, pair => pair.Value));
    }

    [Fact]
    public void Start_MissingCommand_Throws()
    {
        ProcessStartInfo? captured = null;
        var launcher = new McpServerProcessLauncher(
            Options.Create(new McpServerLaunchOptions { Command = $"supportpilot-missing-command-{Guid.NewGuid():N}" }),
            McpServerEnvironment.Default,
            startInfo =>
            {
                captured = startInfo;
                return McpServerProcess.Start(startInfo, NullLogger<McpServerProcess>.Instance);
            });

        Assert.Throws<Win32Exception>(() => launcher.Start(new AgentTicketContext("acme", "usr-1001")));

        Assert.NotNull(captured);
        Assert.False(captured.UseShellExecute);
        Assert.Equal("", captured.Arguments);
    }

    [Fact]
    public void Start_PassesTheMarketplaceConnectionStringInTheEnvironmentOnly()
    {
        const string password = "SENTINEL-launcher-pw";
        const string marketplace = "Host=db.internal;Username=mcp_reader;Password=" + password;
        var starts = new List<ProcessStartInfo>();
        var environment = new Dictionary<string, string?> { ["PATH"] = "/bin" };
        var launcher = new McpServerProcessLauncher(
            Options.Create(new McpServerLaunchOptions { Command = "dotnet", Arguments = ["McpServer.dll"], MarketplaceConnectionString = marketplace }),
            () => environment,
            startInfo =>
            {
                starts.Add(startInfo);
                return new FakeMcpServerProcess(Stream.Null, Stream.Null);
            });

        launcher.Start(new AgentTicketContext("acme", "usr-1001"));

        var started = Assert.Single(starts);
        Assert.Equal(
            new Dictionary<string, string?> { ["PATH"] = "/bin", ["ConnectionStrings__Marketplace"] = marketplace },
            started.Environment.ToDictionary(pair => pair.Key, pair => pair.Value));
        Assert.Equal(["McpServer.dll", "--SupportPilot:ArgumentsEnd=1", "--Ticket:TenantId", "acme", "--Ticket:RequesterId", "usr-1001"], started.ArgumentList);
        Assert.DoesNotContain(started.ArgumentList, argument => argument.Contains(password, StringComparison.Ordinal));
        Assert.DoesNotContain(password, started.Arguments);
    }
}
