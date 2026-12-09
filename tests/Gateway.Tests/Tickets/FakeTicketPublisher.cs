using System.Collections.Concurrent;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

/// <summary>
/// In-memory <see cref="ITicketPublisher"/> that records calls, and can throw or wait until cancelled: for every message,
/// or only the first time a given ticket is published (<see cref="FailOnce"/>, <see cref="HangOnce"/>).
/// </summary>
internal sealed class FakeTicketPublisher : ITicketPublisher
{
    private readonly ConcurrentQueue<(TicketSubmitted Message, long Sequence)> _calls = new();

    public Exception? ExceptionToThrow { get; init; }

    public bool WaitUntilCancelled { get; init; }

    public bool ObservedCancellation { get; private set; }

    /// <summary>Ticket ids whose first publish throws the given exception.</summary>
    public ConcurrentDictionary<Guid, Exception> FailOnce { get; } = new();

    /// <summary>Ticket ids whose first publish waits until cancelled.</summary>
    public ConcurrentDictionary<Guid, bool> HangOnce { get; } = new();

    public IReadOnlyList<TicketSubmitted> Messages => _calls.Select(call => call.Message).ToList();

    public IReadOnlyList<long> Sequences => _calls.Select(call => call.Sequence).ToList();

    public async Task PublishAsync(TicketSubmitted message, CancellationToken cancellationToken)
    {
        _calls.Enqueue((message, CallSequence.Next()));

        if (WaitUntilCancelled || HangOnce.TryRemove(message.TicketId, out _))
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                ObservedCancellation = cancellationToken.IsCancellationRequested;
                throw;
            }
        }

        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        if (FailOnce.TryRemove(message.TicketId, out var failure))
        {
            throw failure;
        }
    }
}
