using Npgsql;
using NpgsqlTypes;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// Reads and decides refund requests in PostgreSQL with parameterized SQL. The <c>refund_requests</c> table comes
/// from the <c>SupportPilot.Database</c> migrations; this store never creates schema.
/// </summary>
public sealed class PostgresRefundRequestStore : IRefundRequestStore
{
    private const string Columns =
        "id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, decided_at, decided_by";

    private const string ListPendingSql = $"""
        SELECT {Columns}
        FROM refund_requests
        WHERE tenant_id = $1 AND status = 'Pending'
        ORDER BY created_at, id
        LIMIT $2
        """;

    // One statement: only a Pending row of this tenant changes, so two concurrent decisions cannot both succeed.
    private const string DecideSql = $"""
        UPDATE refund_requests
        SET status = $3, decided_by = $4, decided_at = $5
        WHERE id = $1 AND tenant_id = $2 AND status = 'Pending'
        RETURNING {Columns}
        """;

    private const string StatusSql = "SELECT status FROM refund_requests WHERE id = $1 AND tenant_id = $2";

    private readonly NpgsqlDataSource _dataSource;

    public PostgresRefundRequestStore(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<IReadOnlyList<RefundRequestView>> ListPendingAsync(string tenantId, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        await using var command = _dataSource.CreateCommand(ListPendingSql);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit, NpgsqlDbType = NpgsqlDbType.Integer });

        var requests = new List<RefundRequestView>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            requests.Add(await ReadAsync(reader, cancellationToken));
        }

        return requests;
    }

    public async Task<RefundDecisionResult> DecideAsync(
        Guid id,
        string tenantId,
        RefundRequestStatus decision,
        string decidedBy,
        DateTimeOffset decidedAt,
        CancellationToken cancellationToken)
    {
        if (decision is not (RefundRequestStatus.Approved or RefundRequestStatus.Rejected))
        {
            throw new ArgumentException("A decision must be Approved or Rejected.", nameof(decision));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(decidedBy);

        await using (var update = _dataSource.CreateCommand(DecideSql))
        {
            AddIdAndTenant(update, id, tenantId);
            update.Parameters.Add(new NpgsqlParameter<string> { TypedValue = decision.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
            update.Parameters.Add(new NpgsqlParameter<string> { TypedValue = decidedBy, NpgsqlDbType = NpgsqlDbType.Text });
            update.Parameters.Add(new NpgsqlParameter<DateTimeOffset>
            {
                TypedValue = decidedAt.ToUniversalTime(),
                NpgsqlDbType = NpgsqlDbType.TimestampTz,
            });

            await using var reader = await update.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                return new RefundDecisionResult.Decided(await ReadAsync(reader, cancellationToken));
            }
        }

        // Nothing changed: tell an unknown id (or another tenant's) apart from a request that is no longer Pending.
        await using var select = _dataSource.CreateCommand(StatusSql);
        AddIdAndTenant(select, id, tenantId);
        var status = await select.ExecuteScalarAsync(cancellationToken);
        return status is string text
            ? new RefundDecisionResult.AlreadyDecided(RefundRequestStatusText.Parse(text))
            : new RefundDecisionResult.NotFound();
    }

    private static void AddIdAndTenant(NpgsqlCommand command, Guid id, string tenantId)
    {
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId, NpgsqlDbType = NpgsqlDbType.Text });
    }

    private static async Task<RefundRequestView> ReadAsync(NpgsqlDataReader reader, CancellationToken cancellationToken) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetFieldValue<string[]>(4),
        reader.GetDecimal(5),
        reader.GetString(6),
        reader.GetString(7),
        RefundRequestStatusText.Parse(reader.GetString(8)),
        reader.GetFieldValue<DateTimeOffset>(9),
        await reader.IsDBNullAsync(10, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(10),
        await reader.IsDBNullAsync(11, cancellationToken) ? null : reader.GetString(11));
}
