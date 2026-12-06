using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SupportPilot.Marketplace;
using SupportPilot.McpServer.Context;
using SupportPilot.McpServer.Tests.Tools;

namespace SupportPilot.McpServer.Tests;

public class McpServerServiceCollectionExtensionsTests
{
    // A valid connection string that is never opened; the password is a sentinel no message or log may contain.
    private const string SentinelPassword = "s3ntinel-marketplace-pw";
    private const string MarketplaceConnectionString = "Host=127.0.0.1;Port=1;Database=none;Username=reader;Password=" + SentinelPassword;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> ValidSettings() => new()
    {
        ["Ticket:TenantId"] = "acme",
        ["Ticket:RequesterId"] = "usr-1001",
        ["ConnectionStrings:Marketplace"] = MarketplaceConnectionString,
    };

    private static IHost BuildHost(Dictionary<string, string?> settings, bool stdio, ILoggerProvider? logs = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings);
        if (logs is not null)
        {
            builder.Logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs);
        }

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
        // A valid marketplace connection string, so the ticket context is the only failure.
        settings["ConnectionStrings:Marketplace"] = MarketplaceConnectionString;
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
        using var host = BuildHost(ValidSettings(), stdio: true);

        Assert.Equal(new TicketContext("acme", "usr-1001"), host.Services.GetRequiredService<TicketContext>());
        Assert.Same(host.Services.GetRequiredService<TicketContext>(), host.Services.GetRequiredService<TicketContext>());
        Assert.IsType<LedgerMarketplace>(host.Services.GetRequiredService<IMarketplaceReader>());
        Assert.IsType<PostgresRefundLedger>(host.Services.GetRequiredService<IRefundLedgerReader>());
    }

    [Fact]
    public void Resolve_McpServerHost_HasNoRefundWriter()
    {
        // The MCP server only proposes refunds: it can never move money.
        using var host = BuildHost(ValidSettings(), stdio: true);

        Assert.Null(host.Services.GetService<IMarketplaceRefundWriter>());
        Assert.Empty(host.Services.GetServices<IMarketplaceRefundWriter>());
        Assert.Empty(host.Services.GetServices<IProcessLocalRefundWriter>());
    }

    [Fact]
    public async Task Start_WithValidTicketContext_Succeeds()
    {
        var logs = new CapturingLoggerProvider();
        using var host = BuildHost(ValidSettings(), stdio: false, logs);

        await host.StartAsync(Ct);
        await host.StopAsync(Ct);

        // Starting validates the connection string but never connects and never logs it.
        Assert.DoesNotContain(SentinelPassword, logs.AllText);
        Assert.DoesNotContain("Port=1", logs.AllText);
    }

    public static TheoryData<string?> InvalidMarketplaceConnectionStrings() => new()
    {
        null!,
        "",
        "   ",
        "Hots=127.0.0.1;Password=" + SentinelPassword,
        "not a connection string " + SentinelPassword,
        "Host=127.0.0.1;Port=not-a-port;Password=" + SentinelPassword,
    };

    [Theory]
    [MemberData(nameof(InvalidMarketplaceConnectionStrings))]
    public async Task Start_WithoutAValidMarketplaceConnectionString_FailsNamingTheKeyOnly(string? connectionString)
    {
        var settings = ValidSettings();
        settings["ConnectionStrings:Marketplace"] = connectionString;
        var logs = new CapturingLoggerProvider();
        using var host = BuildHost(settings, stdio: false, logs);

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Ct));

        Assert.Contains("ConnectionStrings:Marketplace", exception.Message);
        Assert.DoesNotContain(SentinelPassword, exception.Message);
        Assert.DoesNotContain("Hots", exception.Message);
        Assert.DoesNotContain("not-a-port", exception.Message);
        Assert.DoesNotContain(SentinelPassword, logs.AllText);
    }

    [Theory]
    [InlineData("Host=127.0.0.1;Port=5432;Database=supportpilot;Username=mcp;Password=x", true)]
    [InlineData("Host=db.internal;Username=mcp", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("Host", false)]
    [InlineData("Unknown=1", false)]
    public void Validator_AcceptsOnlyNpgsqlConnectionStrings(string? connectionString, bool valid)
    {
        var result = new MarketplaceStoreOptionsValidator().Validate(null, new MarketplaceStoreOptions { ConnectionString = connectionString });

        Assert.Equal(valid, result.Succeeded);
        if (!valid)
        {
            Assert.All(result.Failures!, failure => Assert.StartsWith("ConnectionStrings:Marketplace ", failure));
        }
    }

    [Fact]
    public void Resolve_InvalidMarketplaceConnectionString_ThrowsBeforeConnecting()
    {
        var settings = ValidSettings();
        settings["ConnectionStrings:Marketplace"] = null;
        using var host = BuildHost(settings, stdio: false);

        var exception = Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<IMarketplaceReader>());
        Assert.Contains("ConnectionStrings:Marketplace is required.", exception.Failures);
    }

    [Fact]
    public async Task Resolve_FakeLedger_ReplacesTheDatabase()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(ValidSettings());
        builder.Services.AddSupportPilotMcpServer(builder.Configuration, _ => { });
        builder.Services.AddSingleton<IRefundLedgerReader>(new FakeRefundLedger().Set("acme", "pay-1001", 100.00m));
        using var host = builder.Build();

        var payment = await host.Services.GetRequiredService<IMarketplaceReader>().GetPaymentAsync("acme", "pay-1001", Ct);

        Assert.Equal(100.00m, payment?.RefundedAmount);
    }

    [Fact]
    public void Resolve_InvalidTicketContext_Throws()
    {
        var settings = ValidSettings();
        settings["Ticket:RequesterId"] = "usr 1001";
        using var host = BuildHost(settings, stdio: false);

        Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<TicketContext>());
    }
}
