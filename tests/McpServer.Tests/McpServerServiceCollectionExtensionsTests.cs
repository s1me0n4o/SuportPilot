using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SupportPilot.Marketplace;
using SupportPilot.McpServer.Context;

namespace SupportPilot.McpServer.Tests;

public class McpServerServiceCollectionExtensionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IHost BuildHost(Dictionary<string, string?> settings, bool stdio)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings);
        if (stdio)
        {
            builder.Services.AddSupportPilotMcpServer(builder.Configuration);
        }
        else
        {
            // No transport, so starting the host never runs the stdio loop over the test process's console.
            builder.Services.AddSupportPilotMcpServer(builder.Configuration, _ => { });
        }

        return builder.Build();
    }

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public async Task Start_WithoutTicketContext_Fails(Dictionary<string, string?> settings)
    {
        using var host = BuildHost(settings, stdio: false);

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Ct));

        Assert.Contains("Ticket:", exception.Message);
    }

    public static TheoryData<Dictionary<string, string?>> InvalidSettings() => new()
    {
        new Dictionary<string, string?>(),
        new Dictionary<string, string?> { ["Ticket:TenantId"] = "acme" },
        new Dictionary<string, string?> { ["Ticket:RequesterId"] = "usr-1001" },
        new Dictionary<string, string?> { ["Ticket:TenantId"] = "Acme", ["Ticket:RequesterId"] = "usr-1001" },
    };

    [Fact]
    public void Resolve_WithTicketContext_ReturnsConfiguredContext()
    {
        using var host = BuildHost(
            new Dictionary<string, string?> { ["Ticket:TenantId"] = "acme", ["Ticket:RequesterId"] = "usr-1001" }, stdio: true);

        Assert.Equal(new TicketContext("acme", "usr-1001"), host.Services.GetRequiredService<TicketContext>());
        Assert.Same(host.Services.GetRequiredService<TicketContext>(), host.Services.GetRequiredService<TicketContext>());
        Assert.IsType<InMemoryMarketplace>(host.Services.GetRequiredService<IMarketplaceReader>());
    }

    [Fact]
    public void Resolve_McpServerHost_HasNoRefundWriter()
    {
        // The MCP server only proposes refunds: it can never move money.
        using var host = BuildHost(
            new Dictionary<string, string?> { ["Ticket:TenantId"] = "acme", ["Ticket:RequesterId"] = "usr-1001" }, stdio: true);

        Assert.Null(host.Services.GetService<IMarketplaceRefundWriter>());
    }

    [Fact]
    public async Task Start_WithValidTicketContext_Succeeds()
    {
        using var host = BuildHost(
            new Dictionary<string, string?> { ["Ticket:TenantId"] = "acme", ["Ticket:RequesterId"] = "usr-1001" }, stdio: false);

        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    [Fact]
    public void Resolve_InvalidTicketContext_Throws()
    {
        using var host = BuildHost(
            new Dictionary<string, string?> { ["Ticket:TenantId"] = "acme", ["Ticket:RequesterId"] = "usr 1001" }, stdio: false);

        Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<TicketContext>());
    }
}
