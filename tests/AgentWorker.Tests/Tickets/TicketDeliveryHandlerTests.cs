using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Tests.Agent;
using SupportPilot.AgentWorker.Tests.Answering;
using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Tickets;

public class TicketDeliveryHandlerTests
{
    private const ulong Tag = 42;
    private const string ExceptionMessage = "secret failure detail";

    private static readonly TicketSubmitted Ticket = new(
        Guid.Parse("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b"),
        "acme",
        "user-42",
        "Order not delivered",
        "My order never arrived ✓",
        new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ValidMessage_HandlerSucceeds_AcksOnce()
    {
        var handler = new FakeTicketHandler();
        var channel = new FakeDeliveryChannel();

        await CreateHandler(handler).HandleAsync(Delivery(), channel, Ct);

        Assert.Equal(Ticket, Assert.Single(handler.Tickets));
        var call = Assert.Single(channel.Calls);
        Assert.Equal(new FakeDeliveryChannel.Call("ack", Tag), call);
    }

    [Fact]
    public async Task HandlerFails_FirstAttempt_RepublishesToFirstRetryQueueThenAcks()
    {
        var handler = new FakeTicketHandler { Throw = new InvalidOperationException(ExceptionMessage) };
        var channel = new FakeDeliveryChannel();
        var delivery = Delivery();

        await CreateHandler(handler).HandleAsync(delivery, channel, Ct);

        Assert.Equal(["publish", "ack"], channel.Calls.Select(call => call.Kind));
        var publish = channel.Calls[0];
        Assert.Equal("supportpilot.tickets.submitted.retry.5000ms", publish.Queue);
        Assert.Equal(delivery.Body.ToArray(), publish.Body);
        var properties = publish.Properties!;
        Assert.Equal(Ticket.TicketId.ToString(), properties.MessageId);
        Assert.Equal("application/json", properties.ContentType);
        Assert.Equal("ticket.submitted", properties.Type);
        Assert.True(properties.Persistent);
        Assert.Equal(2, properties.Headers![TicketHeaders.Attempt]);
        Assert.Equal(typeof(InvalidOperationException).FullName, properties.Headers[TicketHeaders.ErrorType]);
        Assert.DoesNotContain(properties.Headers.Values, value => value?.ToString()?.Contains(ExceptionMessage) == true);
        Assert.False(properties.Headers.ContainsKey(TicketHeaders.DeadLetterReason));
        Assert.Equal(Tag, channel.Calls[1].DeliveryTag);
    }

    [Theory]
    [InlineData(1, "supportpilot.tickets.submitted.retry.5000ms", 2)]
    [InlineData(2, "supportpilot.tickets.submitted.retry.30000ms", 3)]
    [InlineData(3, "supportpilot.tickets.submitted.retry.120000ms", 4)]
    public async Task HandlerFails_SelectsRetryQueueByAttempt(int attempt, string expectedQueue, int nextAttempt)
    {
        var handler = new FakeTicketHandler { Throw = new IOException() };
        var channel = new FakeDeliveryChannel();

        await CreateHandler(handler).HandleAsync(Delivery(attempt: attempt), channel, Ct);

        Assert.Equal(["publish", "ack"], channel.Calls.Select(call => call.Kind));
        Assert.Equal(expectedQueue, channel.Calls[0].Queue);
        Assert.Equal(nextAttempt, channel.Calls[0].Properties!.Headers![TicketHeaders.Attempt]);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(99)]
    public async Task HandlerFails_LastAttempt_DeadLettersThenAcks(int attempt)
    {
        var handler = new FakeTicketHandler { Throw = new IOException(ExceptionMessage) };
        var channel = new FakeDeliveryChannel();

        await CreateHandler(handler).HandleAsync(Delivery(attempt: attempt), channel, Ct);

        Assert.Equal(["publish", "ack"], channel.Calls.Select(call => call.Kind));
        var publish = channel.Calls[0];
        Assert.Equal("supportpilot.tickets.submitted.dead-letter", publish.Queue);
        var headers = publish.Properties!.Headers!;
        Assert.Equal(TicketHeaders.ReasonMaxAttempts, headers[TicketHeaders.DeadLetterReason]);
        Assert.Equal(attempt, headers[TicketHeaders.Attempt]);
        Assert.Equal(typeof(IOException).FullName, headers[TicketHeaders.ErrorType]);
        Assert.Single(handler.Tickets);
    }

    public static TheoryData<string, byte[]> InvalidBodies()
    {
        var valid = Ticket.ToUtf8Json();
        return new TheoryData<string, byte[]>
        {
            { "non-JSON", Encoding.UTF8.GetBytes("not json at all") },
            { "empty", [] },
            { "null literal", Encoding.UTF8.GetBytes("null") },
            { "invalid UTF-8", [0x7B, 0x22, 0xFF, 0xFE, 0x22, 0x7D] },
            { "wrong type", Encoding.UTF8.GetBytes("{\"ticketId\":12}") },
            { "empty ticketId", (Ticket with { TicketId = Guid.Empty }).ToUtf8Json() },
            { "missing tenantId", WithoutProperty(valid, "tenantId") },
            { "whitespace tenantId", (Ticket with { TenantId = "  " }).ToUtf8Json() },
            { "missing requesterId", WithoutProperty(valid, "requesterId") },
            { "whitespace requesterId", (Ticket with { RequesterId = "\t" }).ToUtf8Json() },
            { "missing subject", WithoutProperty(valid, "subject") },
            { "whitespace subject", (Ticket with { Subject = " " }).ToUtf8Json() },
            { "missing body", WithoutProperty(valid, "body") },
            { "whitespace body", (Ticket with { Body = "\n" }).ToUtf8Json() },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public async Task InvalidMessage_DeadLettersWithoutCallingHandler(string description, byte[] body)
    {
        _ = description;
        var handler = new FakeTicketHandler();
        var channel = new FakeDeliveryChannel();

        await CreateHandler(handler).HandleAsync(Delivery(body: body), channel, Ct);

        Assert.Empty(handler.Tickets);
        Assert.Equal(["publish", "ack"], channel.Calls.Select(call => call.Kind));
        var publish = channel.Calls[0];
        Assert.Equal("supportpilot.tickets.submitted.dead-letter", publish.Queue);
        Assert.Equal(body, publish.Body);
        Assert.Equal(TicketHeaders.ReasonInvalidMessage, publish.Properties!.Headers![TicketHeaders.DeadLetterReason]);
    }

    [Fact]
    public async Task HandlerTimesOut_IsRetried()
    {
        var handler = new FakeTicketHandler { WaitUntilCancelled = true };
        var channel = new FakeDeliveryChannel();
        var options = new TicketConsumerOptions { HandlerTimeout = TimeSpan.FromMilliseconds(200) };

        var run = CreateHandler(handler, options).HandleAsync(Delivery(), channel, Ct);
        await run.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.True(Assert.Single(handler.Tokens).IsCancellationRequested);
        Assert.Equal(["publish", "ack"], channel.Calls.Select(call => call.Kind));
        Assert.Equal("supportpilot.tickets.submitted.retry.5000ms", channel.Calls[0].Queue);
        Assert.Equal(TicketHeaders.ErrorTypeTimeout, channel.Calls[0].Properties!.Headers![TicketHeaders.ErrorType]);
    }

    [Fact]
    public async Task HandlerThrowsOperationCanceled_NotFromShutdown_IsRetried()
    {
        var handler = new FakeTicketHandler { Throw = new OperationCanceledException() };
        var channel = new FakeDeliveryChannel();

        await CreateHandler(handler).HandleAsync(Delivery(), channel, Ct);

        Assert.Equal(["publish", "ack"], channel.Calls.Select(call => call.Kind));
        Assert.Equal(typeof(OperationCanceledException).FullName, channel.Calls[0].Properties!.Headers![TicketHeaders.ErrorType]);
    }

    [Fact]
    public async Task Shutdown_DuringHandler_NacksWithRequeue()
    {
        var handler = new FakeTicketHandler { WaitUntilCancelled = true };
        var channel = new FakeDeliveryChannel();
        using var stopping = new CancellationTokenSource();

        var run = CreateHandler(handler).HandleAsync(Delivery(), channel, stopping.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await stopping.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        var call = Assert.Single(channel.Calls);
        Assert.Equal(new FakeDeliveryChannel.Call("nack", Tag, Requeue: true), call);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task RepublishFails_NacksWithRequeue(int attempt)
    {
        var handler = new FakeTicketHandler { Throw = new IOException() };
        var channel = new FakeDeliveryChannel { OnPublish = FakeDeliveryChannel.PublishBehavior.Throw };

        await CreateHandler(handler).HandleAsync(Delivery(attempt: attempt), channel, Ct);

        var call = Assert.Single(channel.Calls);
        Assert.Equal(new FakeDeliveryChannel.Call("nack", Tag, Requeue: true), call);
    }

    [Fact]
    public async Task RepublishTimesOut_NacksWithRequeue()
    {
        var handler = new FakeTicketHandler { Throw = new IOException() };
        var channel = new FakeDeliveryChannel { OnPublish = FakeDeliveryChannel.PublishBehavior.WaitUntilCancelled };
        var options = new TicketConsumerOptions { PublishTimeout = TimeSpan.FromMilliseconds(200) };

        var run = CreateHandler(handler, options).HandleAsync(Delivery(), channel, Ct);
        await run.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        var call = Assert.Single(channel.Calls);
        Assert.Equal(new FakeDeliveryChannel.Call("nack", Tag, Requeue: true), call);
    }

    [Fact]
    public async Task InvalidMessage_DeadLetterPublishFails_NacksWithRequeue()
    {
        var handler = new FakeTicketHandler();
        var channel = new FakeDeliveryChannel { OnPublish = FakeDeliveryChannel.PublishBehavior.Throw };

        await CreateHandler(handler).HandleAsync(Delivery(body: Encoding.UTF8.GetBytes("nope")), channel, Ct);

        Assert.Empty(handler.Tickets);
        Assert.Equal(new FakeDeliveryChannel.Call("nack", Tag, Requeue: true), Assert.Single(channel.Calls));
    }

    [Fact]
    public async Task Republish_DropsBrokerDeathHeaders_KeepsCustomHeaders()
    {
        var handler = new FakeTicketHandler { Throw = new IOException() };
        var channel = new FakeDeliveryChannel();
        var delivery = Delivery(attempt: 2, extraHeaders: new Dictionary<string, object?>
        {
            ["x-death"] = new List<object>(),
            ["x-first-death-queue"] = "q"u8.ToArray(),
            ["x-custom"] = "kept"u8.ToArray(),
        });

        await CreateHandler(handler).HandleAsync(delivery, channel, Ct);

        var headers = channel.Calls[0].Properties!.Headers!;
        Assert.False(headers.ContainsKey("x-death"));
        Assert.False(headers.ContainsKey("x-first-death-queue"));
        Assert.Equal("kept"u8.ToArray(), headers["x-custom"]);
        Assert.Equal(3, headers[TicketHeaders.Attempt]);
    }

    [Fact]
    public async Task Logs_DoNotContainTicketContent()
    {
        var provider = new CapturingLoggerProvider();
        using var factory = provider.CreateFactory();
        var handler = new FakeTicketHandler { Throw = new InvalidOperationException(ExceptionMessage + " " + Ticket.Body) };
        var channel = new FakeDeliveryChannel();

        await CreateHandler(handler, logger: factory.CreateLogger<TicketDeliveryHandler>())
            .HandleAsync(Delivery(attempt: 4), channel, Ct);

        Assert.Equal("supportpilot.tickets.submitted.dead-letter", channel.Calls[0].Queue);
        var logs = provider.AllText;
        Assert.Contains(Ticket.TicketId.ToString(), logs);
        Assert.Contains(Ticket.TenantId, logs);
        Assert.Contains(typeof(InvalidOperationException).FullName!, logs);
        Assert.DoesNotContain(Ticket.Subject, logs);
        Assert.DoesNotContain(Ticket.Body, logs);
        Assert.DoesNotContain(Ticket.RequesterId, logs);
        Assert.DoesNotContain(ExceptionMessage, logs);
    }

    [Fact]
    public async Task AnsweringHandler_ModelFails_RetriesThenAcksAndSavesNothing()
    {
        var chatClient = new FakeChatClient { Throw = new HttpRequestException(ExceptionMessage) };
        var store = new FakeTicketAnswerStore { Status = TicketStatus.Pending };
        var answeringHandler = new AnsweringTicketHandler(
            store,
            AgentTestFactory.CreateAnswerer(chatClient, modelOptions: new ModelOptions { ModelId = "m", MaxOutputTokens = 64 }),
            TimeProvider.System,
            NullLogger<AnsweringTicketHandler>.Instance);
        var channel = new FakeDeliveryChannel();

        await CreateHandler(answeringHandler).HandleAsync(Delivery(), channel, Ct);

        Assert.Single(chatClient.Calls);
        Assert.Empty(store.Saves);
        Assert.Equal(["publish", "ack"], channel.Calls.Select(call => call.Kind));
        var publish = channel.Calls[0];
        Assert.Equal("supportpilot.tickets.submitted.retry.5000ms", publish.Queue);
        Assert.Equal(2, publish.Properties!.Headers![TicketHeaders.Attempt]);
        Assert.Equal(typeof(HttpRequestException).FullName, publish.Properties.Headers[TicketHeaders.ErrorType]);
        Assert.Equal(Tag, channel.Calls[1].DeliveryTag);
    }

    [Fact]
    public async Task AnsweringHandler_ModelRequestTimesOut_RetriesThenAcksAndSavesNothing()
    {
        // The real Anthropic chat client over a fake HTTP handler that never answers: the SDK's
        // request timeout (below the handler timeout) fires, with no SDK retry, and the failure
        // takes the queue's normal retry path.
        var http = new FakeModelHttpHandler { WaitUntilCancelled = true };
        var modelOptions = new ModelOptions
        {
            Provider = "Anthropic",
            ModelId = "claude-test-model",
            ApiKey = "sk-ant-fake",
            MaxOutputTokens = 64,
            RequestTimeout = TimeSpan.FromMilliseconds(200),
        };
        using var chatClient = ChatClientFactory.Create(modelOptions, http.CreateClient());
        var store = new FakeTicketAnswerStore { Status = TicketStatus.Pending };
        var answeringHandler = new AnsweringTicketHandler(
            store,
            AgentTestFactory.CreateAnswerer(chatClient, modelOptions: modelOptions),
            TimeProvider.System,
            NullLogger<AnsweringTicketHandler>.Instance);
        var channel = new FakeDeliveryChannel();

        await CreateHandler(answeringHandler, new TicketConsumerOptions { HandlerTimeout = TimeSpan.FromSeconds(30) })
            .HandleAsync(Delivery(), channel, Ct)
            .WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(1, http.Requests);
        Assert.Empty(store.Saves);
        Assert.Equal(["publish", "ack"], channel.Calls.Select(call => call.Kind));
        var publish = channel.Calls[0];
        Assert.Equal("supportpilot.tickets.submitted.retry.5000ms", publish.Queue);
        Assert.Equal(2, publish.Properties!.Headers![TicketHeaders.Attempt]);
        Assert.Equal(typeof(TaskCanceledException).FullName, publish.Properties.Headers[TicketHeaders.ErrorType]);
        Assert.Equal(Tag, channel.Calls[1].DeliveryTag);
    }

    private static TicketDeliveryHandler CreateHandler(
        ITicketHandler handler,
        TicketConsumerOptions? options = null,
        ILogger<TicketDeliveryHandler>? logger = null)
    {
        options ??= new TicketConsumerOptions();
        return new TicketDeliveryHandler(
            handler,
            Options.Create(options),
            TicketTopology.Default(options),
            logger ?? NullLogger<TicketDeliveryHandler>.Instance);
    }

    private static TicketDelivery Delivery(int? attempt = null, byte[]? body = null, Dictionary<string, object?>? extraHeaders = null)
    {
        var headers = extraHeaders ?? new Dictionary<string, object?>();
        if (attempt is not null)
        {
            headers[TicketHeaders.Attempt] = attempt.Value;
        }

        var properties = new BasicProperties
        {
            MessageId = Ticket.TicketId.ToString(),
            ContentType = "application/json",
            Type = "ticket.submitted",
            Persistent = true,
            Headers = headers,
        };
        return new TicketDelivery(Tag, properties, body ?? Ticket.ToUtf8Json());
    }

    private static byte[] WithoutProperty(byte[] json, string name)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        Assert.True(node.Remove(name));
        return Encoding.UTF8.GetBytes(node.ToJsonString());
    }
}
