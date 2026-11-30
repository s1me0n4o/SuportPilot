using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Tickets;

/// <summary>
/// Records ack, nack and publish calls in order. Publishing can be set to throw or to wait until cancelled.
/// </summary>
public sealed class FakeDeliveryChannel : IDeliveryChannel
{
    public enum PublishBehavior { Succeed, Throw, WaitUntilCancelled }

    public sealed record Call(string Kind, ulong DeliveryTag = 0, bool Requeue = false, string? Queue = null,
        BasicProperties? Properties = null, byte[]? Body = null);

    public PublishBehavior OnPublish { get; set; } = PublishBehavior.Succeed;

    public List<Call> Calls { get; } = [];

    public IEnumerable<Call> Publishes => Calls.Where(call => call.Kind == "publish");

    public Task AckAsync(ulong deliveryTag, CancellationToken ct)
    {
        Calls.Add(new Call("ack", deliveryTag));
        return Task.CompletedTask;
    }

    public Task NackAsync(ulong deliveryTag, bool requeue, CancellationToken ct)
    {
        Calls.Add(new Call("nack", deliveryTag, requeue));
        return Task.CompletedTask;
    }

    public async Task PublishAsync(string queue, BasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        switch (OnPublish)
        {
            case PublishBehavior.Throw:
                throw new IOException("publish failed");
            case PublishBehavior.WaitUntilCancelled:
                await Task.Delay(Timeout.Infinite, ct);
                break;
        }

        Calls.Add(new Call("publish", Queue: queue, Properties: properties, Body: body.ToArray()));
    }
}

/// <summary>
/// Succeeds, throws a given exception, or waits until cancelled. Records the tickets and tokens it received.
/// </summary>
public sealed class FakeTicketHandler : ITicketHandler
{
    public Exception? Throw { get; set; }

    public bool WaitUntilCancelled { get; set; }

    public ConcurrentQueue<TicketSubmitted> Tickets { get; } = new();

    public List<CancellationToken> Tokens { get; } = [];

    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task HandleAsync(TicketSubmitted ticket, CancellationToken cancellationToken)
    {
        Tickets.Enqueue(ticket);
        Tokens.Add(cancellationToken);
        Started.TrySetResult();
        if (WaitUntilCancelled)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (Throw is not null)
        {
            throw Throw;
        }
    }
}

/// <summary>
/// Counts calls and throws the configured exception.
/// </summary>
public sealed class FakeRabbitMqConnector : IRabbitMqConnector
{
    private int _calls;

    public FakeRabbitMqConnector(Func<Exception> exception)
    {
        Exception = exception;
    }

    public Func<Exception> Exception { get; }

    public int Calls => Volatile.Read(ref _calls);

    public Task<IConnection> ConnectAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromException<IConnection>(Exception());
    }
}

/// <summary>
/// Collects every formatted log line, with its exception text when there is one.
/// </summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public string AllText => string.Join(Environment.NewLine, Lines);

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

    public void Dispose()
    {
    }

    public ILoggerFactory CreateFactory() => LoggerFactory.Create(builder =>
    {
        builder.SetMinimumLevel(LogLevel.Trace);
        builder.AddProvider(this);
    });

    private sealed class CapturingLogger(CapturingLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            provider.Lines.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
        }
    }
}
