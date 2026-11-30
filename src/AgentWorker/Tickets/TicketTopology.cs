using RabbitMQ.Client;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tickets;

/// <summary>
/// The queues the AgentWorker uses. The submitted queue is declared exactly as the Gateway declares it
/// (durable, no arguments). Each retry queue holds messages for its delay (x-message-ttl) and then
/// dead-letters them back to the submitted queue. The delay is part of the retry queue's name, so a
/// changed delay creates a new queue instead of conflicting with an existing queue's arguments.
/// </summary>
public sealed class TicketTopology
{
    private readonly IReadOnlyList<TimeSpan> _retryDelays;

    public TicketTopology(string submittedQueue, IReadOnlyList<TimeSpan> retryDelays)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(submittedQueue);
        ArgumentNullException.ThrowIfNull(retryDelays);

        SubmittedQueue = submittedQueue;
        DeadLetterQueue = submittedQueue + ".dead-letter";
        _retryDelays = retryDelays.ToArray();

        var queues = new List<QueueSpec>
        {
            new(SubmittedQueue, null),
            new(DeadLetterQueue, null),
        };
        foreach (var delay in _retryDelays.Distinct())
        {
            queues.Add(new QueueSpec(RetryQueueName(delay), new Dictionary<string, object?>
            {
                ["x-message-ttl"] = (long)delay.TotalMilliseconds,
                ["x-dead-letter-exchange"] = string.Empty,
                ["x-dead-letter-routing-key"] = SubmittedQueue,
            }));
        }

        Queues = queues;
    }

    public static TicketTopology Default(TicketConsumerOptions options) =>
        new(TicketQueues.Submitted, options.EffectiveRetryDelays);

    public string SubmittedQueue { get; }

    public string DeadLetterQueue { get; }

    public IReadOnlyList<QueueSpec> Queues { get; }

    /// <summary>
    /// The retry queue for a message whose attempt <paramref name="failedAttempt"/> (1-based) failed.
    /// </summary>
    public string RetryQueueFor(int failedAttempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failedAttempt, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(failedAttempt, _retryDelays.Count);
        return RetryQueueName(_retryDelays[failedAttempt - 1]);
    }

    public async Task DeclareAsync(IChannel channel, CancellationToken ct)
    {
        foreach (var queue in Queues)
        {
            await channel.QueueDeclareAsync(
                queue: queue.Name,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: queue.Arguments,
                cancellationToken: ct);
        }
    }

    private string RetryQueueName(TimeSpan delay) => $"{SubmittedQueue}.retry.{(long)delay.TotalMilliseconds}ms";

    public sealed record QueueSpec(string Name, IDictionary<string, object?>? Arguments);
}
