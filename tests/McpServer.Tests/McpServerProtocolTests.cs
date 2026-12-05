using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SupportPilot.McpServer.Context;
using SupportPilot.McpServer.Tests.Tools;

namespace SupportPilot.McpServer.Tests;

/// <summary>
/// A real MCP client talking to the server over a pair of in-memory pipes, with the production tool registration.
/// No child process and no network.
/// </summary>
public class McpServerProtocolTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class Connection : IAsyncDisposable
    {
        public required IHost Host { get; init; }

        public required McpClient Client { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Host.StopAsync(CancellationToken.None);
            Host.Dispose();
        }
    }

    private static async Task<Connection> ConnectAsync(string tenantId, string requesterId, CancellationToken cancellationToken)
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ticket:TenantId"] = tenantId,
            ["Ticket:RequesterId"] = requesterId,
        });
        builder.Services.AddSupportPilotMcpServer(
            builder.Configuration,
            mcp => mcp.WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()));
        var host = builder.Build();
        await host.StartAsync(cancellationToken);

        var client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
            cancellationToken: cancellationToken);
        return new Connection { Host = host, Client = client };
    }

    private static CancellationTokenSource TimeoutSource()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(Timeout);
        return source;
    }

    [Fact]
    public async Task ListTools_ExposesOnlyIdParameters()
    {
        using var timeout = TimeoutSource();
        await using var connection = await ConnectAsync("acme", "usr-1001", timeout.Token);

        var tools = await connection.Client.ListToolsAsync(cancellationToken: timeout.Token);

        Assert.Equal(["get_order", "get_payment", "get_user_history", "issue_refund"], tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, tool => Assert.False(string.IsNullOrWhiteSpace(tool.Description)));
        Assert.All(tools.Where(tool => tool.Name.StartsWith("get_", StringComparison.Ordinal)), tool =>
            Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint, tool.Name));

        var schemas = tools.ToDictionary(tool => tool.Name, tool => tool.JsonSchema);
        Assert.Equal(["orderId"], PropertyNames(schemas["get_order"]));
        Assert.Equal(["orderId"], Required(schemas["get_order"]));
        Assert.Equal(["paymentId"], PropertyNames(schemas["get_payment"]));
        Assert.Equal(["paymentId"], Required(schemas["get_payment"]));
        Assert.Empty(PropertyNames(schemas["get_user_history"]));

        foreach (var (name, schema) in schemas)
        {
            Assert.All(PropertyNames(schema), property =>
            {
                Assert.DoesNotContain("tenant", property, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("requester", property, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("user", property, StringComparison.OrdinalIgnoreCase);
            });
        }
    }

    [Fact]
    public async Task ListTools_IssueRefundTakesOnlyOrderIdAndReason()
    {
        using var timeout = TimeoutSource();
        await using var connection = await ConnectAsync("acme", "usr-1001", timeout.Token);

        var tools = await connection.Client.ListToolsAsync(cancellationToken: timeout.Token);

        var refund = Assert.Single(tools, tool => tool.Name == "issue_refund");
        Assert.False(string.IsNullOrWhiteSpace(refund.Description));
        Assert.Contains("does not move money", refund.Description, StringComparison.Ordinal);
        Assert.Contains("already released to the freelancer", refund.Description, StringComparison.Ordinal);
        Assert.Contains("while a dispute the client opened on the order is open", refund.Description, StringComparison.Ordinal);
        Assert.Contains("two approvers", refund.Description, StringComparison.Ordinal);
        Assert.Equal(["orderId", "reason"], PropertyNames(refund.JsonSchema).Order(StringComparer.Ordinal));
        Assert.Equal(["orderId", "reason"], Required(refund.JsonSchema).Order(StringComparer.Ordinal));

        var annotations = refund.ProtocolTool.Annotations;
        Assert.NotNull(annotations);
        Assert.False(annotations.ReadOnlyHint);
        Assert.False(annotations.DestructiveHint);
        Assert.True(annotations.IdempotentHint);
        Assert.False(annotations.OpenWorldHint);
    }

    [Fact]
    public async Task CallTool_IssueRefund_ReturnsTheProposalAndIgnoresSmuggledArguments()
    {
        using var timeout = TimeoutSource();
        await using var connection = await ConnectAsync("acme", "usr-1001", timeout.Token);

        var result = await connection.Client.CallToolAsync(
            "issue_refund",
            new Dictionary<string, object?>
            {
                ["orderId"] = "ord-1001",
                ["reason"] = "The logo does not match the brief.",
                ["amount"] = 99999,
                ["tenantId"] = "globex",
                ["paymentIds"] = new[] { "pay-1002" },
                ["kind"] = "clawback",
            },
            cancellationToken: timeout.Token);

        Assert.NotEqual(true, result.IsError);
        using var json = JsonDocument.Parse(ToolResultText.Of(result));
        var root = json.RootElement;
        Assert.Equal("PendingApproval", root.GetProperty("status").GetString());
        Assert.Equal("refund", root.GetProperty("kind").GetString());
        Assert.Equal("ord-1001", root.GetProperty("orderId").GetString());
        Assert.Equal(["pay-1001"], root.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(450.00m, root.GetProperty("amount").GetDecimal());
        Assert.Equal("USD", root.GetProperty("currency").GetString());
    }

    [Fact]
    public async Task CallTool_ExtraTenantOrRequesterArguments_AreIgnored()
    {
        using var timeout = TimeoutSource();
        await using var connection = await ConnectAsync("acme", "usr-1001", timeout.Token);

        // globex ord-1003 is usr-1001's order; acme ord-1003 is not.
        var smuggled = await connection.Client.CallToolAsync(
            "get_order",
            new Dictionary<string, object?>
            {
                ["orderId"] = "ord-1003",
                ["tenantId"] = "globex",
                ["requesterId"] = "usr-1001",
                ["userId"] = "usr-1002",
            },
            cancellationToken: timeout.Token);

        Assert.True(smuggled.IsError);
        Assert.Equal("Order not found.", ToolResultText.Of(smuggled));

        var own = await connection.Client.CallToolAsync(
            "get_order", new Dictionary<string, object?> { ["orderId"] = "ord-1001" }, cancellationToken: timeout.Token);

        Assert.NotEqual(true, own.IsError);
        using var json = JsonDocument.Parse(ToolResultText.Of(own));
        Assert.Equal("ord-1001", json.RootElement.GetProperty("id").GetString());
        Assert.Equal("Logo redesign", json.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task CallTool_UserHistoryWithSmuggledUser_ReturnsTheRequestersOwnHistory()
    {
        using var timeout = TimeoutSource();
        await using var connection = await ConnectAsync("acme", "usr-1001", timeout.Token);

        var result = await connection.Client.CallToolAsync(
            "get_user_history",
            new Dictionary<string, object?> { ["userId"] = "usr-1002", ["tenantId"] = "globex" },
            cancellationToken: timeout.Token);

        Assert.NotEqual(true, result.IsError);
        using var json = JsonDocument.Parse(ToolResultText.Of(result));
        Assert.Equal("Ada Fernwood", json.RootElement.GetProperty("user").GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task CallTool_InvalidId_ReturnsErrorResult()
    {
        using var timeout = TimeoutSource();
        await using var connection = await ConnectAsync("acme", "usr-1001", timeout.Token);

        var result = await connection.Client.CallToolAsync(
            "get_payment", new Dictionary<string, object?> { ["paymentId"] = "../pay" }, cancellationToken: timeout.Token);

        Assert.True(result.IsError);
        Assert.Equal("The paymentId is not valid.", ToolResultText.Of(result));
    }

    private static string[] PropertyNames(JsonElement schema) =>
        schema.TryGetProperty("properties", out var properties)
            ? properties.EnumerateObject().Select(property => property.Name).ToArray()
            : [];

    private static string[] Required(JsonElement schema) =>
        schema.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(item => item.GetString()!).ToArray()
            : [];
}
