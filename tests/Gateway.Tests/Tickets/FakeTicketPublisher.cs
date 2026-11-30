using System.Collections.Concurrent;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

/// <summary>
/// In-memory <see cref="ITicketPublisher"/> that records calls, and can throw or wait until cancelled.
/// </summary>
internal sealed class FakeTicketPublisher : ITicketPublisher
{
    private readonly ConcurrentQueue<(TicketSubmitted Message, long Sequence)> _calls = new();

    public Exception? ExceptionToThrow { get; init; }

    public bool WaitUntilCancelled { get; init; }

    public bool ObservedCancellation { get; private set; }

    public IReadOnlyList<TicketSubmitted> Messages => _calls.Select(call => call.Message).ToList();

    public IReadOnlyList<long> Sequences => _calls.Select(call => call.Sequence).ToList();

    public async Task PublishAsync(TicketSubmitted message, CancellationToken cancellationToken)
    {
        _calls.Enqueue((message, CallSequence.Next()));

        if (WaitUntilCancelled)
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
    }
}
