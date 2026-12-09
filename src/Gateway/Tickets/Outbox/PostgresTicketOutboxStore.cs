using Npgsql;
using NpgsqlTypes;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tickets.Outbox;

/// <summary>
/// Claims unpublished Pending tickets with <c>FOR UPDATE SKIP LOCKED</c>, in a transaction that stays open until the batch
/// is committed or disposed. Parameterized SQL only; the <c>tickets</c> table comes from the migrations.
/// </summary>
public sealed class PostgresTicketOutboxStore : ITicketOutboxStore
{
    private const string ClaimSql = """
        SELECT id, tenant_id, requester_id, subject, body, created_at
        FROM tickets
        WHERE published_at IS NULL AND status = 'Pending' AND created_at <= $1
        ORDER BY created_at, id
        LIMIT $2
        FOR UPDATE SKIP LOCKED
        """;

    private const string MarkPublishedSql = "UPDATE tickets SET published_at = $2 WHERE id = $1 AND published_at IS NULL";

    private readonly NpgsqlDataSource _dataSource;

    public PostgresTicketOutboxStore(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<ITicketOutboxBatch> ClaimAsync(DateTimeOffset createdBefore, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(cancellationToken);
            var tickets = new List<TicketSubmitted>();
            await using (var command = new NpgsqlCommand(ClaimSql, connection, transaction))
            {
                command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>
                {
                    TypedValue = createdBefore.ToUniversalTime(),
                    NpgsqlDbType = NpgsqlDbType.TimestampTz,
                });
                command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize, NpgsqlDbType = NpgsqlDbType.Integer });

                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    tickets.Add(new TicketSubmitted(
                        reader.GetGuid(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetFieldValue<DateTimeOffset>(5)));
                }
            }

            return new Batch(connection, transaction, tickets);
        }
        catch
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }

            await connection.DisposeAsync();
            throw;
        }
    }

    private sealed class Batch(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<TicketSubmitted> tickets)
        : ITicketOutboxBatch
    {
        public IReadOnlyList<TicketSubmitted> Tickets { get; } = tickets;

        public async Task MarkPublishedAsync(Guid ticketId, DateTimeOffset publishedAt, CancellationToken cancellationToken)
        {
            await using var command = new NpgsqlCommand(MarkPublishedSql, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId, NpgsqlDbType = NpgsqlDbType.Uuid });
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>
            {
                TypedValue = publishedAt.ToUniversalTime(),
                NpgsqlDbType = NpgsqlDbType.TimestampTz,
            });

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        public Task CommitAsync(CancellationToken cancellationToken) => transaction.CommitAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            // Disposing an uncommitted transaction rolls it back.
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
