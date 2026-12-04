using Npgsql;
using NpgsqlTypes;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds.Execution;

/// <summary>
/// Executes Approved refund requests in PostgreSQL with parameterized SQL, over the <c>refund_requests</c> and
/// <c>tickets</c> tables of the <c>SupportPilot.Database</c> migrations; this store never creates schema.
/// </summary>
/// <remarks>
/// The row lock is held during the backend call on purpose: two executors never run one request at the same time, and
/// a crash before the commit leaves the row Approved, so the next run replays the backend's result through its
/// idempotency key instead of refunding again.
/// </remarks>
public sealed class PostgresRefundExecutionStore : IRefundExecutionStore
{
    private const string ListApprovedSql = """
        SELECT id, tenant_id
        FROM refund_requests
        WHERE status = 'Approved'
        ORDER BY decided_at, id
        LIMIT $1
        """;

    // SKIP LOCKED: a row another executor holds is skipped rather than waited for.
    private const string SelectForUpdateSql = """
        SELECT ticket_id, requester_id, order_id, payment_ids, amount, currency, status
        FROM refund_requests
        WHERE id = $1 AND tenant_id = $2
        FOR UPDATE SKIP LOCKED
        """;

    private const string UpdateRequestSql = """
        UPDATE refund_requests
        SET status = $3, executed_at = $4, failure_reason = $5
        WHERE id = $1 AND tenant_id = $2 AND status = 'Approved'
        """;

    private const string UpdateTicketSql = """
        UPDATE tickets
        SET answer = $3, answered_at = $4
        WHERE id = $1 AND tenant_id = $2
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresRefundExecutionStore(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<IReadOnlyList<ApprovedRefundKey>> ListApprovedAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        await using var command = _dataSource.CreateCommand(ListApprovedSql);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit, NpgsqlDbType = NpgsqlDbType.Integer });

        var keys = new List<ApprovedRefundKey>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            keys.Add(new ApprovedRefundKey(reader.GetGuid(0), reader.GetString(1)));
        }

        return keys;
    }

    public async Task<RefundExecutionStoreResult> ExecuteAsync(
        Guid id,
        string tenantId,
        Func<ApprovedRefund, CancellationToken, Task<RefundExecutionRecord>> execute,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(execute);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        // Disposing the transaction without a commit rolls it back: every early return and every failure writes nothing.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        ApprovedRefund refund;
        RefundRequestStatus status;
        await using (var select = new NpgsqlCommand(SelectForUpdateSql, connection, transaction))
        {
            AddIdAndTenant(select, id, tenantId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return new RefundExecutionStoreResult.Skipped();
            }

            refund = new ApprovedRefund(
                id,
                tenantId,
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetFieldValue<string[]>(3),
                reader.GetDecimal(4),
                reader.GetString(5));
            status = RefundRequestStatusText.Parse(reader.GetString(6));
        }

        if (status != RefundRequestStatus.Approved)
        {
            return new RefundExecutionStoreResult.NotApproved(status);
        }

        var record = await execute(refund, cancellationToken);
        ArgumentNullException.ThrowIfNull(record);
        record.Validate();

        await using (var update = new NpgsqlCommand(UpdateRequestSql, connection, transaction))
        {
            AddIdAndTenant(update, id, tenantId);
            update.Parameters.Add(Text(record.Status.ToString()));
            update.Parameters.Add(Timestamp(record.ExecutedAt));
            update.Parameters.Add(new NpgsqlParameter
            {
                Value = (object?)record.FailureCode ?? DBNull.Value,
                NpgsqlDbType = NpgsqlDbType.Text,
            });
            // The row is locked and was Approved, so the update always changes it.
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("The locked Approved refund request was not updated.");
            }
        }

        // The ticket and its tenant come from the locked row, never from the callback.
        await using (var ticket = new NpgsqlCommand(UpdateTicketSql, connection, transaction))
        {
            AddIdAndTenant(ticket, refund.TicketId, refund.TenantId);
            ticket.Parameters.Add(Text(record.TicketAnswer));
            ticket.Parameters.Add(Timestamp(record.ExecutedAt));
            await ticket.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new RefundExecutionStoreResult.Recorded(record.Status);
    }

    private static void AddIdAndTenant(NpgsqlCommand command, Guid id, string tenantId)
    {
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(Text(tenantId));
    }

    private static NpgsqlParameter<string> Text(string value) => new() { TypedValue = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter<DateTimeOffset> Timestamp(DateTimeOffset value) =>
        new() { TypedValue = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };
}
