using Microsoft.Extensions.DependencyInjection;

namespace SupportPilot.Marketplace.Tests;

public class MarketplaceServiceCollectionExtensionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AddSampleMarketplace_RegistersSingletonReaderOverSeed()
    {
        var services = new ServiceCollection();

        var returned = services.AddSampleMarketplace();
        using var provider = services.BuildServiceProvider();

        Assert.Same(services, returned);
        var descriptor = Assert.Single(services, service => service.ServiceType == typeof(IMarketplaceReader));
        Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
        var first = provider.GetRequiredService<IMarketplaceReader>();
        var second = provider.GetRequiredService<IMarketplaceReader>();
        Assert.Same(first, second);
        Assert.IsType<InMemoryMarketplace>(first);
        // Least privilege: no writer, and the reader cannot be resolved as one.
        Assert.DoesNotContain(services, service => service.ServiceType == typeof(IMarketplaceRefundWriter));
        Assert.DoesNotContain(services, service => service.ServiceType == typeof(IProcessLocalRefundWriter));
        Assert.Null(provider.GetService<IMarketplaceRefundWriter>());

        Assert.Equal("Logo redesign", (await first.GetOrderAsync("acme", "ord-1001", Ct))?.Title);
        Assert.Equal("Data pipeline audit", (await first.GetOrderAsync("globex", "ord-1001", Ct))?.Title);
    }

    [Fact]
    public void AddSampleMarketplace_NullServices_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => MarketplaceServiceCollectionExtensions.AddSampleMarketplace(null!));
    }

    [Fact]
    public async Task AddSampleMarketplaceWithRefunds_RegistersOneInstanceAsReaderAndWriter()
    {
        var services = new ServiceCollection();

        var returned = services.AddSampleMarketplaceWithRefunds();
        using var provider = services.BuildServiceProvider();

        Assert.Same(services, returned);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, service => service.ServiceType == typeof(IMarketplaceReader)).Lifetime);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, service => service.ServiceType == typeof(IMarketplaceRefundWriter)).Lifetime);
        var reader = provider.GetRequiredService<IMarketplaceReader>();
        var writer = provider.GetRequiredService<IMarketplaceRefundWriter>();
        Assert.IsType<InMemoryMarketplace>(reader);
        Assert.Same(reader, writer);
        Assert.Same(writer, provider.GetRequiredService<IMarketplaceRefundWriter>());

        // The same instance is registered as process-local, so the Gateway can guard against a second executor.
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, service => service.ServiceType == typeof(IProcessLocalRefundWriter)).Lifetime);
        Assert.Same(writer, provider.GetRequiredService<IProcessLocalRefundWriter>());

        // A refund made through the writer is visible through the reader.
        var result = await writer.RefundPaymentsAsync(
            new PaymentRefund("acme", "key", "ord-1001", "usr-1001", ["pay-1001"], 450.00m, "USD"), Ct);
        Assert.IsType<PaymentRefundResult.Refunded>(result);
        Assert.Equal(PaymentStatus.Refunded, (await reader.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
    }

    [Fact]
    public void InMemoryMarketplace_IsAProcessLocalRefundWriter()
    {
        Assert.IsAssignableFrom<IProcessLocalRefundWriter>(new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded()));
    }

    [Fact]
    public void AddSampleMarketplaceWithRefunds_NullServices_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => MarketplaceServiceCollectionExtensions.AddSampleMarketplaceWithRefunds(null!));
    }
}
