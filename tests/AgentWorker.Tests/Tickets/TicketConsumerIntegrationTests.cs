using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Tickets;

/// <summary>
/// Opt-in tests against the real RabbitMQ from infra/docker-compose.yml.
/// Run with SUPPORTPILOT_INTEGRATION_TESTS=1; override the connection string with ConnectionStrings__RabbitMq.
/// Each test uses its own disposable queues (supportpilot.test.{guid}) and never touches the real ticket queue.
/// </summary>
public class TicketConsumerIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";
    private const string DefaultRabbitMq = "amqp://supportpilot:supportpilot@localhost:5672/";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ValidMessage_IsHandledAndAcked()
    {
        SkipUnlessOptedIn();
        TimeSpan[] delays = [TimeSpan.FromMilliseconds(100)];
        var topology = NewTopology(delays);
        var handler = new FakeTicketHandler();
        var ticket = NewTicket();

        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Ct);
        try
        {
            using (var consumer = CreateConsumer(topology, delays, handler))
            {
                await consumer.StartAsync(Ct);
                await PublishAsync(channel, topology, topology.SubmittedQueue, ticket.ToUtf8Json(), ticket.TicketId.ToString());

                await WaitUntilAsync(() => !handler.Tickets.IsEmpty);
                await consumer.StopAsync(Ct);
            }

            Assert.Equal(ticket, Assert.Single(handler.Tickets));
            // After the consumer closed its channel an unacked message would be back in the queue.
            Assert.Equal(0u, await channel.MessageCountAsync(topology.SubmittedQueue, Ct));
            Assert.Equal(0u, await channel.MessageCountAsync(topology.DeadLetterQueue, Ct));
        }
        finally
        {
            await DeleteQueuesAsync(channel, topology);
        }
    }

    [Fact]
    public async Task FailingHandler_RetriesThenDeadLetters()
    {
        SkipUnlessOptedIn();
        TimeSpan[] delays = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200)];
        var topology = NewTopology(delays);
        var handler = new FakeTicketHandler { Throw = new IOException("always fails") };
        var ticket = NewTicket();

        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Ct);
        try
        {
            BasicGetResult? deadLettered;
            using (var consumer = CreateConsumer(topology, delays, handler))
            {
                await consumer.StartAsync(Ct);
                await PublishAsync(channel, topology, topology.SubmittedQueue, ticket.ToUtf8Json(), ticket.TicketId.ToString());

                deadLettered = await GetOneAsync(channel, topology.DeadLetterQueue);
                await consumer.StopAsync(Ct);
            }

            Assert.Equal(3, handler.Tickets.Count);
            Assert.All(handler.Tickets, received => Assert.Equal(ticket, received));
            var headers = deadLettered.BasicProperties.Headers!;
            Assert.Equal(3, Convert.ToInt32(headers[TicketHeaders.Attempt]));
            Assert.Equal(TicketHeaders.ReasonMaxAttempts, HeaderString(headers[TicketHeaders.DeadLetterReason]));
            Assert.Equal(typeof(IOException).FullName, HeaderString(headers[TicketHeaders.ErrorType]));
            Assert.False(headers.ContainsKey("x-death"));
            Assert.Equal(ticket.TicketId.ToString(), deadLettered.BasicProperties.MessageId);
            Assert.True(deadLettered.BasicProperties.Persistent);
            Assert.Equal(ticket, TicketSubmitted.FromUtf8Json(deadLettered.Body.Span));
            Assert.Equal(0u, await channel.MessageCountAsync(topology.SubmittedQueue, Ct));
        }
        finally
        {
            await DeleteQueuesAsync(channel, topology);
        }
    }

    [Fact]
    public async Task InvalidMessage_GoesStraightToDeadLetter()
    {
        SkipUnlessOptedIn();
        TimeSpan[] delays = [TimeSpan.FromMilliseconds(100)];
        var topology = NewTopology(delays);
        var handler = new FakeTicketHandler();
        var body = Encoding.UTF8.GetBytes("this is not json");

        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Ct);
        try
        {
            BasicGetResult? deadLettered;
            using (var consumer = CreateConsumer(topology, delays, handler))
            {
                await consumer.StartAsync(Ct);
                await PublishAsync(channel, topology, topology.SubmittedQueue, body, "bad-message");

                deadLettered = await GetOneAsync(channel, topology.DeadLetterQueue);
                await consumer.StopAsync(Ct);
            }

            Assert.Empty(handler.Tickets);
            Assert.Equal(body, deadLettered.Body.ToArray());
            var headers = deadLettered.BasicProperties.Headers!;
            Assert.Equal(TicketHeaders.ReasonInvalidMessage, HeaderString(headers[TicketHeaders.DeadLetterReason]));
            Assert.Equal(1, Convert.ToInt32(headers[TicketHeaders.Attempt]));
            Assert.Equal(0u, await channel.MessageCountAsync(topology.SubmittedQueue, Ct));
        }
        finally
        {
            await DeleteQueuesAsync(channel, topology);
        }
    }

    [Fact]
    public async Task Topology_IsCompatibleWithGatewayDeclaration()
    {
        SkipUnlessOptedIn();
        var topology = NewTopology([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)]);

        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Ct);
        try
        {
            await topology.DeclareAsync(channel, Ct);
            // A second declaration (a worker restart) is idempotent too.
            await topology.DeclareAsync(channel, Ct);

            // Exactly what RabbitMqTicketPublisher declares: a conflict would close the channel with PRECONDITION_FAILED.
            var result = await channel.QueueDeclareAsync(
                queue: topology.SubmittedQueue,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: null,
                cancellationToken: Ct);

            Assert.Equal(topology.SubmittedQueue, result.QueueName);
            Assert.True(channel.IsOpen);
        }
        finally
        {
            await DeleteQueuesAsync(channel, topology);
        }
    }

    private static void SkipUnlessOptedIn() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", SkipReason);

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable("ConnectionStrings__RabbitMq");
        return string.IsNullOrWhiteSpace(value) ? DefaultRabbitMq : value;
    }

    private static Task<IConnection> ConnectAsync() =>
        new ConnectionFactory { Uri = new Uri(ConnectionString()) }.CreateConnectionAsync(Ct);

    private static TicketTopology NewTopology(TimeSpan[] retryDelays) =>
        new($"supportpilot.test.{Guid.NewGuid():N}", retryDelays);

    private static TicketSubmitted NewTicket() => new(
        Guid.CreateVersion7(), "acme", "user-42", "Integration subject", "Integration body ✓", DateTimeOffset.UtcNow);

    private static RabbitMqTicketConsumer CreateConsumer(TicketTopology topology, TimeSpan[] retryDelays, ITicketHandler handler)
    {
        var options = Options.Create(new TicketConsumerOptions
        {
            RetryDelays = retryDelays,
            HandlerTimeout = TimeSpan.FromSeconds(5),
            PublishTimeout = TimeSpan.FromSeconds(5),
            ReconnectDelay = TimeSpan.FromMilliseconds(200),
        });
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:RabbitMq"] = ConnectionString() })
            .Build();
        var deliveryHandler = new TicketDeliveryHandler(handler, options, topology, NullLogger<TicketDeliveryHandler>.Instance);
        return new RabbitMqTicketConsumer(
            new RabbitMqConnector(configuration), topology, deliveryHandler, options, NullLogger<RabbitMqTicketConsumer>.Instance);
    }

    private static async Task PublishAsync(IChannel channel, TicketTopology topology, string queue, byte[] body, string messageId)
    {
        // Declare first so the publish cannot race the consumer's own declaration.
        await topology.DeclareAsync(channel, Ct);
        var properties = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = messageId,
            Type = "ticket.submitted",
        };
        await channel.BasicPublishAsync(string.Empty, queue, mandatory: false, properties, body, Ct);
    }

    private static async Task<BasicGetResult> GetOneAsync(IChannel channel, string queue)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            var result = await channel.BasicGetAsync(queue, autoAck: true, Ct);
            if (result is not null)
            {
                return result;
            }

            await Task.Delay(50, Ct);
        }

        Assert.Fail($"No message arrived in {queue} within {WaitLimit}.");
        return null!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Condition not met within {WaitLimit}.");
            await Task.Delay(50, Ct);
        }

        // Give the consumer a moment to ack before it is stopped.
        await Task.Delay(200, Ct);
    }

    private static string HeaderString(object? value) => value switch
    {
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        _ => value?.ToString() ?? "",
    };

    private static async Task DeleteQueuesAsync(IChannel channel, TicketTopology topology)
    {
        foreach (var queue in topology.Queues)
        {
            try
            {
                await channel.QueueDeleteAsync(queue.Name, ifUnused: false, ifEmpty: false, cancellationToken: CancellationToken.None);
            }
            catch (Exception)
            {
                // Best effort cleanup.
            }
        }
    }
}
