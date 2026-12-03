using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Agent;
using SupportPilot.AgentWorker.Tests.Tickets;

namespace SupportPilot.AgentWorker.Tests.Agent;

public class McpToolSessionTests
{
    private static readonly AgentTicketContext Context = new("acme", "usr-1001");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static CancellationTokenSource TimeoutSource()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(Timeout);
        return source;
    }

    [Fact]
    public async Task Tools_ExposeOnlyAllowlistedTools()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token);
        var provider = new CapturingLoggerProvider();
        using var loggerFactory = provider.CreateFactory();
        var factory = new McpToolSessionFactory(
            new FakeMcpServerProcessLauncher(server.Process),
            Options.Create(new AgentOptions()),
            loggerFactory,
            TimeSpan.FromMilliseconds(200));

        await using var session = await factory.StartAsync(Context, timeout.Token);

        Assert.Equal(
            ["get_order", "get_payment", "get_user_history", "issue_refund"],
            session.Tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.All(session.Tools, tool => Assert.IsNotType<Microsoft.Extensions.AI.AIFunction>(tool, exactMatch: false));
        // Every tool the server lists is allowlisted, so there is no warning.
        Assert.DoesNotContain(provider.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SearchPoliciesFromMcpServer_IsNotExposed()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token, withPolicyNamedTool: true);
        var provider = new CapturingLoggerProvider();
        using var loggerFactory = provider.CreateFactory();
        var factory = new McpToolSessionFactory(
            new FakeMcpServerProcessLauncher(server.Process),
            Options.Create(new AgentOptions { ToolCallTimeout = TimeSpan.FromSeconds(5) }),
            loggerFactory,
            TimeSpan.FromMilliseconds(200));

        await using var session = await factory.StartAsync(Context, timeout.Token);
        var outcome = await session.CallAsync(
            AgentTools.SearchPolicies, new Dictionary<string, object?> { ["query"] = "fees", ["tenantId"] = "globex" }, timeout.Token);

        Assert.Equal(
            ["get_order", "get_payment", "get_user_history", "issue_refund"],
            session.Tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Equal(new ToolCallOutcome(true, McpToolSession.UnknownToolText), outcome);
        Assert.Empty(server.State.Calls);
        // The warning names the unknown tool only.
        var warning = Assert.Single(provider.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal));
        Assert.Contains("search_policies", warning);
        Assert.DoesNotContain("issue_refund", warning);
    }

    [Fact]
    public async Task CallAsync_ReturnsTextAndIsErrorOfTheServerTool()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token);
        await using var session = await server.CreateFactory(TimeSpan.FromSeconds(5)).StartAsync(Context, timeout.Token);

        var ok = await session.CallAsync("get_order", new Dictionary<string, object?> { ["orderId"] = "ord-1001" }, timeout.Token);
        var error = await session.CallAsync("get_order", new Dictionary<string, object?> { ["orderId"] = "ord-9999" }, timeout.Token);

        // Text blocks are concatenated; the image block is ignored.
        Assert.Equal(new ToolCallOutcome(false, "{\"id\":\"ord-1001\",\"status\":\"Delivered\"}"), ok);
        Assert.Equal(new ToolCallOutcome(true, "Order not found."), error);
        Assert.Equal(["get_order", "get_order"], server.State.Calls);
    }

    [Fact]
    public async Task CallAsync_NonAllowlistedTool_IsUnknownAndNotSent()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token);
        await using var session = await server.CreateFactory(TimeSpan.FromSeconds(5)).StartAsync(Context, timeout.Token);

        var invented = await session.CallAsync("get_everything", null, timeout.Token);
        var wrongCase = await session.CallAsync("GET_ORDER", null, timeout.Token);
        var wrongCaseRefund = await session.CallAsync("Issue_Refund", null, timeout.Token);

        Assert.Equal(new ToolCallOutcome(true, "Unknown tool."), invented);
        Assert.Equal(new ToolCallOutcome(true, "Unknown tool."), wrongCaseRefund);
        Assert.Equal(new ToolCallOutcome(true, "Unknown tool."), wrongCase);
        Assert.Empty(server.State.Calls);
    }

    [Fact]
    public async Task CallAsync_IssueRefund_ReachesTheServer()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token);
        await using var session = await server.CreateFactory(TimeSpan.FromSeconds(5)).StartAsync(Context, timeout.Token);

        var outcome = await session.CallAsync(
            AgentTools.IssueRefund,
            new Dictionary<string, object?> { ["orderId"] = "ord-1001", ["reason"] = "The logo is unusable." },
            timeout.Token);

        Assert.Equal(new ToolCallOutcome(false, TestServerTools.ProposalFor("ord-1001")), outcome);
        Assert.Equal(["issue_refund"], server.State.Calls);
    }

    [Fact]
    public async Task CallAsync_HangingTool_TimesOut()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token);
        await using var session = await server.CreateFactory(TimeSpan.FromMilliseconds(300)).StartAsync(Context, timeout.Token);

        var outcome = await session.CallAsync("get_user_history", null, timeout.Token);

        Assert.Equal(new ToolCallOutcome(true, "The tool did not respond in time."), outcome);
        Assert.False(timeout.IsCancellationRequested);
    }

    [Fact]
    public async Task CallAsync_ThrowingTool_FailsWithoutTheMessage()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token);
        var provider = new CapturingLoggerProvider();
        using var loggerFactory = provider.CreateFactory();
        var factory = new McpToolSessionFactory(
            new FakeMcpServerProcessLauncher(server.Process),
            Options.Create(new AgentOptions()),
            loggerFactory,
            TimeSpan.FromMilliseconds(200));
        await using var session = await factory.StartAsync(Context, timeout.Token);

        var outcome = await session.CallAsync("get_payment", new Dictionary<string, object?> { ["paymentId"] = "pay-protocol" }, timeout.Token);

        Assert.Equal(new ToolCallOutcome(true, "The tool failed."), outcome);
        Assert.Contains(provider.Lines, line => line.Contains("Tool get_payment failed with McpProtocolException", StringComparison.Ordinal));
        Assert.DoesNotContain(TestServerTools.ThrowMessage, provider.AllText);
    }

    [Fact]
    public async Task CallAsync_ToolThrowingAnOrdinaryException_IsAnErrorWithoutTheMessage()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token);
        await using var session = await server.CreateFactory(TimeSpan.FromSeconds(5)).StartAsync(Context, timeout.Token);

        var outcome = await session.CallAsync("get_payment", new Dictionary<string, object?> { ["paymentId"] = "pay-1001" }, timeout.Token);

        // The SDK server reports the failure as an error result; the exception message never leaves the server.
        Assert.True(outcome.IsError);
        Assert.DoesNotContain(TestServerTools.ThrowMessage, outcome.Text);
    }

    [Fact]
    public async Task CallAsync_CallerCancels_Propagates()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token);
        await using var session = await server.CreateFactory(TimeSpan.FromSeconds(5)).StartAsync(Context, timeout.Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        caller.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.CallAsync("get_user_history", null, caller.Token));
    }

    [Fact]
    public async Task Dispose_KillsLingeringProcessOnce()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token);
        var session = await server.CreateFactory(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200)).StartAsync(Context, timeout.Token);

        await session.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        await session.DisposeAsync().AsTask().WaitAsync(timeout.Token);

        Assert.Equal(1, server.Process.Kills);
        Assert.Equal(1, server.Process.Disposals);
        Assert.True(server.Process.HasExited);
    }

    [Fact]
    public async Task Dispose_ClosesStandardInput_SoTheServerExitsWithoutAKill()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token, exitOnInputClosed: true);
        var session = await server.CreateFactory(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)).StartAsync(Context, timeout.Token);

        await session.DisposeAsync().AsTask().WaitAsync(timeout.Token);

        Assert.True(server.Process.HasExited);
        Assert.Equal(0, server.Process.Kills);
        Assert.Equal(1, server.Process.Disposals);
    }

    [Fact]
    public async Task Dispose_ProcessThatExits_IsNotKilled()
    {
        using var timeout = TimeoutSource();
        await using var server = await InMemoryMcpServer.StartAsync(timeout.Token);
        var session = await server.CreateFactory(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)).StartAsync(Context, timeout.Token);
        server.Process.Exit();

        await session.DisposeAsync().AsTask().WaitAsync(timeout.Token);

        Assert.Equal(0, server.Process.Kills);
        Assert.Equal(1, server.Process.Disposals);
    }
}
