using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client.Exceptions;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Tests.Tickets;

public class RabbitMqTicketConsumerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BrokerDown_RetriesUntilStopped()
    {
        var connector = new FakeRabbitMqConnector(() => new BrokerUnreachableException(new IOException("connection refused")));
        using var consumer = CreateConsumer(connector);

        await consumer.StartAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (connector.Calls < 3 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, Ct);
        }

        await consumer.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.True(connector.Calls >= 3, $"Expected at least 3 connection attempts (2 retries), got {connector.Calls}.");
        Assert.NotNull(consumer.ExecuteTask);
        Assert.True(consumer.ExecuteTask.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task MissingConnectionString_StopsWithTheConfigurationError()
    {
        var connector = new FakeRabbitMqConnector(() => new InvalidOperationException(RabbitMqConnector.MissingConnectionStringMessage));
        using var consumer = CreateConsumer(connector);

        await consumer.StartAsync(Ct);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => consumer.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(RabbitMqConnector.MissingConnectionStringMessage, exception.Message);
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task OtherInvalidOperationException_IsRetried()
    {
        var connector = new FakeRabbitMqConnector(() => new InvalidOperationException("something transient"));
        using var consumer = CreateConsumer(connector);

        await consumer.StartAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (connector.Calls < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, Ct);
        }

        await consumer.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.True(connector.Calls >= 2);
        Assert.True(consumer.ExecuteTask!.IsCompletedSuccessfully);
    }

    private static RabbitMqTicketConsumer CreateConsumer(IRabbitMqConnector connector)
    {
        var options = new TicketConsumerOptions { ReconnectDelay = TimeSpan.FromMilliseconds(50) };
        var topology = TicketTopology.Default(options);
        var deliveryHandler = new TicketDeliveryHandler(
            new FakeTicketHandler(), Options.Create(options), topology, NullLogger<TicketDeliveryHandler>.Instance);
        return new RabbitMqTicketConsumer(
            connector, topology, deliveryHandler, Options.Create(options), NullLogger<RabbitMqTicketConsumer>.Instance);
    }
}
