using System.Collections.Concurrent;
using SupportPilot.Gateway.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

/// <summary>
/// In-memory <see cref="ITicketStore"/> that records calls, and can throw or wait until cancelled
/// (both <see cref="AddAsync"/> and <see cref="GetAsync"/>). <see cref="GetAsync"/> returns <see cref="GetResult"/>.
/// <see cref="MarkPublishedAsync"/> records each call with its <see cref="CallSequence"/> and throws
/// <see cref="MarkPublishedException"/> when it is set.
/// </summary>
internal sealed class FakeTicketStore : ITicketStore
{
    private readonly ConcurrentQueue<(Ticket Ticket, long Sequence)> _calls = new();

    public Exception? ExceptionToThrow { get; init; }

    public bool WaitUntilCancelled { get; init; }

    public bool ObservedCancellation { get; private set; }

    public IReadOnlyList<Ticket> Tickets => _calls.Select(call => call.Ticket).ToList();

    public IReadOnlyList<long> Sequences => _calls.Select(call => call.Sequence).ToList();

    public TicketView? GetResult { get; init; }

    public ConcurrentQueue<(Guid Id, string TenantId)> GetCalls { get; } = new();

    public Exception? MarkPublishedException { get; init; }

    public ConcurrentQueue<(Guid Id, DateTimeOffset PublishedAt, long Sequence)> MarkPublishedCalls { get; } = new();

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

    public async Task<TicketView?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken)
    {
        GetCalls.Enqueue((id, tenantId));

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

        return GetResult;
    }

    public Task MarkPublishedAsync(Guid id, DateTimeOffset publishedAt, CancellationToken cancellationToken)
    {
        MarkPublishedCalls.Enqueue((id, publishedAt, CallSequence.Next()));

        return MarkPublishedException is null ? Task.CompletedTask : Task.FromException(MarkPublishedException);
    }
}
