using Npgsql;
using NpgsqlTypes;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tickets;

/// <summary>
/// Stores tickets in PostgreSQL with parameterized SQL. The <c>tickets</c> table comes from the
/// <c>SupportPilot.Database</c> migrations; this store never creates schema.
/// </summary>
public sealed class PostgresTicketStore : ITicketStore
{
    private const string InsertSql = """
        INSERT INTO tickets (id, tenant_id, requester_id, subject, body, status, created_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7)
        """;

    private const string SelectSql = "SELECT id, status, answer FROM tickets WHERE id = $1 AND tenant_id = $2";

    private const string MarkPublishedSql = "UPDATE tickets SET published_at = $2 WHERE id = $1 AND published_at IS NULL";

    private readonly NpgsqlDataSource _dataSource;

    public PostgresTicketStore(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task AddAsync(Ticket ticket, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(InsertSql);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticket.Id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ticket.TenantId, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ticket.RequesterId, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ticket.Subject, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ticket.Body, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ticket.Status.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>
        {
            TypedValue = ticket.CreatedAt.ToUniversalTime(),
            NpgsqlDbType = NpgsqlDbType.TimestampTz,
        });

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<TicketView?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(SelectSql);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId, NpgsqlDbType = NpgsqlDbType.Text });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new TicketView(
            reader.GetGuid(0),
            TicketStatusText.Parse(reader.GetString(1)),
            await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2));
    }

    public async Task MarkPublishedAsync(Guid id, DateTimeOffset publishedAt, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(MarkPublishedSql);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>
        {
            TypedValue = publishedAt.ToUniversalTime(),
            NpgsqlDbType = NpgsqlDbType.TimestampTz,
        });

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
