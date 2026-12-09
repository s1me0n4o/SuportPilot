using System.Collections.Concurrent;
using SupportPilot.Gateway.Tickets.Outbox;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets.Outbox;

/// <summary>
/// In-memory <see cref="ITicketOutboxStore"/>. <see cref="ClaimAsync"/> returns the unpublished tickets created at or
/// before the cutoff, oldest first (created_at, id), at most the batch size, and records each call. A batch's marks
/// apply only when it commits. Claims and commits can throw (one queued exception per call) or wait until cancelled once.
/// </summary>
internal sealed class FakeTicketOutboxStore : ITicketOutboxStore
{
    private readonly ConcurrentDictionary<Guid, TicketSubmitted> _unpublished = new();

    public ConcurrentQueue<(DateTimeOffset CreatedBefore, int BatchSize)> ClaimCalls { get; } = new();

    public ConcurrentQueue<FakeTicketOutboxBatch> Batches { get; } = new();

    public ConcurrentQueue<Exception> ClaimFailures { get; } = new();

    public ConcurrentQueue<Exception> CommitFailures { get; } = new();

    public ConcurrentQueue<Exception> MarkFailures { get; } = new();

    /// <summary>The next claim waits until cancelled.</summary>
    public bool HangOnNextClaim { get; set; }

    public bool ObservedClaimCancellation { get; private set; }

    /// <summary>Every ticket id a committed batch marked published, in commit order.</summary>
    public ConcurrentQueue<Guid> Published { get; } = new();

    public FakeTicketOutboxStore Add(params TicketSubmitted[] tickets)
    {
        foreach (var ticket in tickets)
        {
            _unpublished[ticket.TicketId] = ticket;
        }

        return this;
    }

    public bool IsPublished(Guid id) => !_unpublished.ContainsKey(id);

    public async Task<ITicketOutboxBatch> ClaimAsync(DateTimeOffset createdBefore, int batchSize, CancellationToken cancellationToken)
    {
        ClaimCalls.Enqueue((createdBefore, batchSize));

        if (HangOnNextClaim)
        {
            HangOnNextClaim = false;
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                ObservedClaimCancellation = cancellationToken.IsCancellationRequested;
                throw;
            }
        }

        if (ClaimFailures.TryDequeue(out var failure))
        {
            throw failure;
        }

        var tickets = _unpublished.Values
            .Where(ticket => ticket.CreatedAt <= createdBefore)
            .OrderBy(ticket => ticket.CreatedAt)
            .ThenBy(ticket => ticket.TicketId)
            .Take(batchSize)
            .ToList();
        var batch = new FakeTicketOutboxBatch(this, tickets);
        Batches.Enqueue(batch);
        return batch;
    }

    internal void Apply(IEnumerable<Guid> marked)
    {
        foreach (var id in marked)
        {
            if (_unpublished.TryRemove(id, out _))
            {
                Published.Enqueue(id);
            }
        }
    }
}

/// <summary>One claimed batch: records marks and the commit (each with its <see cref="CallSequence"/>) and the dispose.</summary>
internal sealed class FakeTicketOutboxBatch(FakeTicketOutboxStore store, IReadOnlyList<TicketSubmitted> tickets) : ITicketOutboxBatch
{
    public IReadOnlyList<TicketSubmitted> Tickets { get; } = tickets;

    public ConcurrentQueue<(Guid Id, DateTimeOffset PublishedAt, long Sequence)> Marks { get; } = new();

    public long? CommitSequence { get; private set; }

    public bool Committed { get; private set; }

    public bool Disposed { get; private set; }

    public Task MarkPublishedAsync(Guid ticketId, DateTimeOffset publishedAt, CancellationToken cancellationToken)
    {
        if (store.MarkFailures.TryDequeue(out var failure))
        {
            return Task.FromException(failure);
        }

        Marks.Enqueue((ticketId, publishedAt, CallSequence.Next()));
        return Task.CompletedTask;
    }

    public Task CommitAsync(CancellationToken cancellationToken)
    {
        CommitSequence = CallSequence.Next();
        if (store.CommitFailures.TryDequeue(out var failure))
        {
            return Task.FromException(failure);
        }

        Committed = true;
        store.Apply(Marks.Select(mark => mark.Id));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
