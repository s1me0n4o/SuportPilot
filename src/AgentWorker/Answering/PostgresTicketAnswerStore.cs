using Npgsql;
using NpgsqlTypes;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// Reads ticket status and stores answers in PostgreSQL with parameterized SQL. The schema comes
/// from the <c>SupportPilot.Database</c> migrations; this store never creates it.
/// </summary>
public sealed class PostgresTicketAnswerStore : ITicketAnswerStore
{
    private const string SelectStatusSql = "SELECT status FROM tickets WHERE id = $1 AND tenant_id = $2";

    private const string SaveAnswerSql = """
        UPDATE tickets SET status = 'Answered', answer = $3, answered_at = $4
        WHERE id = $1 AND tenant_id = $2 AND status = 'Pending'
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresTicketAnswerStore(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<TicketStatus?> GetStatusAsync(Guid ticketId, string tenantId, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(SelectStatusSql);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId, NpgsqlDbType = NpgsqlDbType.Text });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return TicketStatusText.Parse(reader.GetString(0));
    }

    public async Task<bool> SaveAnswerAsync(
        Guid ticketId, string tenantId, string answer, DateTimeOffset answeredAt, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(SaveAnswerSql);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = answer, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>
        {
            TypedValue = answeredAt.ToUniversalTime(),
            NpgsqlDbType = NpgsqlDbType.TimestampTz,
        });

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
