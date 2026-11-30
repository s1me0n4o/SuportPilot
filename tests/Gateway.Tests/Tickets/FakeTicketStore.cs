using System.Collections.Concurrent;
using SupportPilot.Gateway.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

/// <summary>
/// In-memory <see cref="ITicketStore"/> that records calls, and can throw or wait until cancelled.
/// </summary>
internal sealed class FakeTicketStore : ITicketStore
{
    private readonly ConcurrentQueue<(Ticket Ticket, long Sequence)> _calls = new();

    public Exception? ExceptionToThrow { get; init; }

    public bool WaitUntilCancelled { get; init; }

    public bool ObservedCancellation { get; private set; }

    public IReadOnlyList<Ticket> Tickets => _calls.Select(call => call.Ticket).ToList();

    public IReadOnlyList<long> Sequences => _calls.Select(call => call.Sequence).ToList();

    public async Task AddAsync(Ticket ticket, CancellationToken cancellationToken)
    {
        _calls.Enqueue((ticket, CallSequence.Next()));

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
