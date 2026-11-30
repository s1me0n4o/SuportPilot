using Npgsql;
using NpgsqlTypes;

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
}
