using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Marketplace;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>The marketplace the production <c>Program</c> registers, without the in-memory test override.</summary>
public class GatewayMarketplaceRegistrationTests
{
    [Fact]
    public void Program_RegistersTheSharedLedgerAndNoProcessLocalWriter()
    {
        // Resolving connects nothing: the ledger is read only when a balance is asked for or a refund executed.
        using var factory = new GatewayAppFactory { UseInMemoryMarketplace = false };
        var services = factory.Services;

        var reader = services.GetRequiredService<IMarketplaceReader>();
        Assert.IsType<LedgerMarketplace>(reader);
        Assert.Same(reader, services.GetRequiredService<IMarketplaceReader>());
        Assert.IsType<PostgresRefundLedger>(services.GetRequiredService<IRefundLedgerReader>());
        Assert.IsType<PostgresRefundLedgerWriter>(services.GetRequiredService<IMarketplaceRefundWriter>());
        Assert.Empty(services.GetServices<IProcessLocalRefundWriter>());
        Assert.Null(services.GetService<IProcessLocalRefundWriter>());

        // One data source for the tickets, the refund requests and the ledger.
        Assert.Single(services.GetServices<NpgsqlDataSource>());
        Assert.IsType<MarketplaceRefundBalanceReader>(services.GetRequiredService<IRefundBalanceReader>());
    }

    [Fact]
    public void TestFactory_ByDefault_UsesTheInMemorySample()
    {
        using var factory = new GatewayAppFactory();
        var services = factory.Services;

        Assert.IsType<InMemoryMarketplace>(services.GetRequiredService<IMarketplaceReader>());
        Assert.Same(services.GetRequiredService<IMarketplaceReader>(), services.GetRequiredService<IProcessLocalRefundWriter>());
        Assert.Null(services.GetService<IRefundLedgerReader>());
    }
}
