using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Tickets;

public class TicketConsumerServiceCollectionExtensionsTests
{
    [Fact]
    public void AddTicketConsumer_RegistersServices_WithoutConnecting()
    {
        // An unreachable broker: resolving must not try it (no connection string is read before start).
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:RabbitMq"] = "amqp://u:p@127.0.0.1:1/" })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTicketConsumer(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<LoggingTicketHandler>(provider.GetRequiredService<ITicketHandler>());
        Assert.Contains(provider.GetServices<IHostedService>(), service => service is RabbitMqTicketConsumer);
        Assert.NotNull(provider.GetRequiredService<TicketDeliveryHandler>());
        Assert.Equal(TicketQueues.Submitted, provider.GetRequiredService<TicketTopology>().SubmittedQueue);
        Assert.IsType<RabbitMqConnector>(provider.GetRequiredService<IRabbitMqConnector>());
    }

    [Fact]
    public void AddTicketConsumer_WithoutConnectionString_StillResolves()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTicketConsumer(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Contains(provider.GetServices<IHostedService>(), service => service is RabbitMqTicketConsumer);
    }

    [Fact]
    public void AddTicketConsumer_ConfiguredDelays_ShapeTheTopology()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TicketConsumer:RetryDelays:0"] = "00:00:01" })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTicketConsumer(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Equal("supportpilot.tickets.submitted.retry.1000ms", provider.GetRequiredService<TicketTopology>().RetryQueueFor(1));
    }
}
