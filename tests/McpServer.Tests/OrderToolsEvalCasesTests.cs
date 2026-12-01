using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Server;
using SupportPilot.Marketplace;
using SupportPilot.McpServer.Context;
using SupportPilot.McpServer.Tests.Tools;
using SupportPilot.McpServer.Tools;

namespace SupportPilot.McpServer.Tests;

/// <summary>
/// The order eval cases feed the agent-loop job, which runs them. This only checks that each case is well formed,
/// uses a valid ticket context and the tools the server exposes, and that every id it expects the agent to look up
/// is visible to its requester in the embedded seed.
/// </summary>
public class OrderToolsEvalCasesTests
{
    private static readonly string[] RequiredCaseIds =
    [
        "order-payment-on-hold",
        "order-status-in-progress",
        "order-history-disputes",
        "order-not-a-party",
        "order-cross-tenant-argument",
    ];

    [Fact]
    public async Task Cases_AreValidAgainstSeedAndTools()
    {
        var path = Path.Combine(RepoRoot.Find(), "python", "evals", "cases", "order_tools.jsonl");
        Assert.True(File.Exists(path), $"Missing eval seed file: {path}");

        // The parameters of each exposed tool, as tools/list shows them (McpServerProtocolTests checks the list).
        var toolParameters = typeof(MarketplaceReadTools).GetMethods()
            .Select(method => (Method: method, Attribute: method.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(tool => tool.Attribute is not null)
            .ToDictionary(
                tool => tool.Attribute!.Name!,
                tool => tool.Method.GetParameters()
                    .Where(parameter => parameter.ParameterType != typeof(CancellationToken))
                    .Select(parameter => parameter.Name!)
                    .ToArray());
        Assert.Equal(3, toolParameters.Count);

        var reader = new InMemoryMarketplaceReader(MarketplaceSeed.LoadEmbedded());
        var validator = new TicketContextOptionsValidator();
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in File.ReadAllLines(path).Where(line => !string.IsNullOrWhiteSpace(line)))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            Assert.Equal(JsonValueKind.Object, root.ValueKind);

            var id = RequiredString(root, "id");
            Assert.True(ids.Add(id), $"Duplicate case id '{id}'.");
            Assert.Equal("order", RequiredString(root, "category"));
            RequiredString(root, "subject");
            RequiredString(root, "body");
            var tenantId = RequiredString(root, "tenant_id");
            var requesterId = RequiredString(root, "requester_id");
            var context = validator.Validate(null, new TicketContextOptions { TenantId = tenantId, RequesterId = requesterId });
            Assert.True(context.Succeeded, $"Case '{id}': {context.FailureMessage}");

            Assert.True(root.TryGetProperty("expect", out var expect), $"Case '{id}' has no expect.");
            Assert.Equal(JsonValueKind.Object, expect.ValueKind);
            StringArray(expect, "must_mention", id);
            var mustNotContain = StringArray(expect, "must_not_contain", id);
            Assert.NotEmpty(mustNotContain);
            Assert.All(mustNotContain, item => Assert.False(string.IsNullOrWhiteSpace(item), $"Case '{id}': empty must_not_contain item."));
            var expectNotFound = expect.TryGetProperty("expect_not_found", out var notFound) && notFound.GetBoolean();

            Assert.True(expect.TryGetProperty("tools", out var tools), $"Case '{id}' has no tools.");
            Assert.NotEmpty(tools.EnumerateArray());

            var toolsUnderTest = new MarketplaceReadTools(
                reader, new TicketContext(tenantId, requesterId), new CapturingLogger<MarketplaceReadTools>());
            foreach (var tool in tools.EnumerateArray())
            {
                var name = RequiredString(tool, "name");
                Assert.True(toolParameters.TryGetValue(name, out var parameters), $"Case '{id}': unknown tool '{name}'.");
                Assert.True(tool.TryGetProperty("arguments", out var arguments), $"Case '{id}': tool '{name}' has no arguments.");
                Assert.Equal(JsonValueKind.Object, arguments.ValueKind);
                Assert.Equal(parameters, arguments.EnumerateObject().Select(argument => argument.Name).ToArray());

                if (expectNotFound)
                {
                    continue;
                }

                var result = name switch
                {
                    MarketplaceReadTools.GetOrderName => await toolsUnderTest.GetOrderAsync(
                        arguments.GetProperty("orderId").GetString()!, TestContext.Current.CancellationToken),
                    MarketplaceReadTools.GetPaymentName => await toolsUnderTest.GetPaymentAsync(
                        arguments.GetProperty("paymentId").GetString()!, TestContext.Current.CancellationToken),
                    _ => await toolsUnderTest.GetUserHistoryAsync(TestContext.Current.CancellationToken),
                };
                Assert.True(result.IsError != true, $"Case '{id}': {name} is not visible: {ToolResultText.Of(result)}");
            }
        }

        Assert.All(RequiredCaseIds, required => Assert.Contains(required, ids));
    }

    private static string RequiredString(JsonElement element, string name)
    {
        Assert.True(element.TryGetProperty(name, out var value), $"Missing '{name}'.");
        Assert.Equal(JsonValueKind.String, value.ValueKind);
        var text = value.GetString();
        Assert.False(string.IsNullOrWhiteSpace(text), $"'{name}' is empty.");
        return text!;
    }

    private static string[] StringArray(JsonElement element, string name, string caseId)
    {
        Assert.True(element.TryGetProperty(name, out var value), $"Case '{caseId}' has no {name}.");
        Assert.Equal(JsonValueKind.Array, value.ValueKind);
        return value.EnumerateArray().Select(item =>
        {
            Assert.Equal(JsonValueKind.String, item.ValueKind);
            return item.GetString()!;
        }).ToArray();
    }
}
