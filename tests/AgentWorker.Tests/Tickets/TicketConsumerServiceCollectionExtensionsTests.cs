using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Tests.Answering;
using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Tickets;

public class TicketConsumerServiceCollectionExtensionsTests
{
    [Fact]
    public void AddTicketConsumer_RegistersServices_WithoutConnecting()
    {
        // An unreachable broker and database: resolving must not try them (no connection is opened before start).
        var settings = ModelOptionsTests.ValidSettings();
        settings["ConnectionStrings:RabbitMq"] = "amqp://u:p@127.0.0.1:1/";
        settings["ConnectionStrings:Postgres"] = "Host=127.0.0.1;Port=1;Database=x;Username=u;Password=p";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTicketConsumer(configuration);
        services.AddTicketAnswering(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<AnsweringTicketHandler>(provider.GetRequiredService<ITicketHandler>());
        Assert.Contains(provider.GetServices<IHostedService>(), service => service is RabbitMqTicketConsumer);
        Assert.NotNull(provider.GetRequiredService<TicketDeliveryHandler>());
        Assert.Equal(TicketQueues.Submitted, provider.GetRequiredService<TicketTopology>().SubmittedQueue);
        Assert.IsType<RabbitMqConnector>(provider.GetRequiredService<IRabbitMqConnector>());
    }

    [Fact]
    public void AddTicketConsumer_WithoutConnectionString_StillResolves()
    {
        // No RabbitMq connection string; the handler's database is configured but never contacted.
        var settings = ModelOptionsTests.ValidSettings();
        settings["ConnectionStrings:Postgres"] = "Host=127.0.0.1;Port=1;Database=x;Username=u;Password=p";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTicketConsumer(configuration);
        services.AddTicketAnswering(configuration);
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
