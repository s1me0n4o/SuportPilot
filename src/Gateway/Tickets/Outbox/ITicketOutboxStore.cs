using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tickets.Outbox;

public interface ITicketOutboxStore
{
    /// <summary>
    /// Opens a transaction and locks up to <paramref name="batchSize"/> Pending tickets with <c>published_at</c> NULL and
    /// <c>created_at</c> at or before <paramref name="createdBefore"/>, oldest first (<c>created_at</c>, <c>id</c>),
    /// skipping rows another transaction holds, so several Gateways never publish the same row at the same time.
    /// </summary>
    Task<ITicketOutboxBatch> ClaimAsync(DateTimeOffset createdBefore, int batchSize, CancellationToken cancellationToken);
}

/// <summary>
/// The tickets one claim locked. Disposing without <see cref="CommitAsync"/> rolls back: nothing is marked.
/// </summary>
public interface ITicketOutboxBatch : IAsyncDisposable
{
    /// <summary>The claimed tickets in order, built from the stored rows only (tenant and requester included).</summary>
    IReadOnlyList<TicketSubmitted> Tickets { get; }

    /// <summary>Sets <c>published_at</c> for a claimed ticket, in the batch's transaction.</summary>
    Task MarkPublishedAsync(Guid ticketId, DateTimeOffset publishedAt, CancellationToken cancellationToken);

    /// <summary>Commits every mark and releases the row locks.</summary>
    Task CommitAsync(CancellationToken cancellationToken);
}
