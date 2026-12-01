using System.IO.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Agent;

namespace SupportPilot.AgentWorker.Tests.Agent;

public class McpToolSessionFactoryTests
{
    private static readonly AgentTicketContext Context = new("acme", "usr-1001");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Startup_Timeout_KillsProcessAndThrows()
    {
        // A process that never answers the initialize request.
        var silent = new Pipe();
        var process = new FakeMcpServerProcess(Stream.Null, silent.Reader.AsStream());
        var launcher = new FakeMcpServerProcessLauncher(process);
        var factory = new McpToolSessionFactory(
            launcher,
            Options.Create(new AgentOptions { McpStartupTimeout = TimeSpan.FromMilliseconds(300) }),
            NullLoggerFactory.Instance);

        await Assert.ThrowsAsync<TimeoutException>(() => factory.StartAsync(Context, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.Equal(1, process.Kills);
        Assert.Equal(1, process.Disposals);
        Assert.Equal(Context, Assert.Single(launcher.Contexts));
    }

    [Fact]
    public async Task Startup_CallerCancels_KillsProcessAndPropagates()
    {
        var silent = new Pipe();
        var process = new FakeMcpServerProcess(Stream.Null, silent.Reader.AsStream());
        var factory = new McpToolSessionFactory(
            new FakeMcpServerProcessLauncher(process), Options.Create(new AgentOptions()), NullLoggerFactory.Instance);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => factory.StartAsync(Context, cts.Token).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.Equal(1, process.Kills);
        Assert.Equal(1, process.Disposals);
    }

    [Fact]
    public async Task Startup_LaunchFails_Propagates()
    {
        var launcher = new ThrowingLauncher();
        var factory = new McpToolSessionFactory(launcher, Options.Create(new AgentOptions()), NullLoggerFactory.Instance);

        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => factory.StartAsync(Context, Ct));
    }

    private sealed class ThrowingLauncher : IMcpServerProcessLauncher
    {
        public IMcpServerProcess Start(AgentTicketContext context) => throw new System.ComponentModel.Win32Exception(2);
    }
}
