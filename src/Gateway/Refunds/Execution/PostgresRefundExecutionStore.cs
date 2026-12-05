using Npgsql;
using NpgsqlTypes;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds.Execution;

/// <summary>
/// Executes Approved refund requests in PostgreSQL with parameterized SQL, over the <c>refund_requests</c>,
/// <c>refund_executions</c> and <c>tickets</c> tables of the <c>SupportPilot.Database</c> migrations; this store never
/// creates schema.
/// </summary>
/// <remarks>
/// An attempt is claimed and committed first (<see cref="ClaimAsync"/>), so a crash or a timeout during the backend call
/// still counts towards <see cref="RefundRetryPolicy.MaxAttempts"/>. The row lock of <see cref="ExecuteAsync"/> is then
/// held during the backend call on purpose: two executors never run one request at the same time, and a crash before
/// the commit leaves the row Approved, so the next attempt replays the backend's result through its idempotency key
/// instead of refunding again. The tenant and the ticket always come from the locked row, never from the callback.
/// </remarks>
public sealed class PostgresRefundExecutionStore : IRefundExecutionStore
{
    private const string ListDueSql = """
        SELECT id, tenant_id
        FROM refund_requests
        WHERE status = 'Approved' AND (next_attempt_at IS NULL OR next_attempt_at <= $1)
        ORDER BY last_attempt_at NULLS FIRST, decided_at, id
        LIMIT $2
        """;

    // SKIP LOCKED: a row another executor holds is skipped rather than waited for. The row is read by column name
    // (ReadLockedAsync), so adding or reordering a column here cannot shift another column's value.
    private const string SelectForUpdateSql = """
        SELECT ticket_id, requester_id, order_id, payment_ids, amount, currency, status, attempt_count, next_attempt_at, kind,
               approved_amount
        FROM refund_requests
        WHERE id = $1 AND tenant_id = $2
        FOR UPDATE SKIP LOCKED
        """;

    private const string ClaimSql = """
        UPDATE refund_requests
        SET attempt_count = $3, last_attempt_at = $4, next_attempt_at = $5
        WHERE id = $1 AND tenant_id = $2 AND status = 'Approved'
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

    private const string InsertExecutionSql = """
        INSERT INTO refund_executions
            (id, tenant_id, refund_request_id, actor, attempt, recorded_at, outcome, backend_result, failure_code, amount, currency)
        VALUES ($1, $2, $3, 'executor', $4, $5, $6, $7, $8, $9, $10)
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresRefundExecutionStore(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<IReadOnlyList<ApprovedRefundKey>> ListDueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        await using var command = _dataSource.CreateCommand(ListDueSql);
        command.Parameters.Add(Timestamp(now));
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit, NpgsqlDbType = NpgsqlDbType.Integer });

        var keys = new List<ApprovedRefundKey>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            keys.Add(new ApprovedRefundKey(reader.GetGuid(reader.GetOrdinal("id")), reader.GetString(reader.GetOrdinal("tenant_id"))));
        }

        return keys;
    }

    public async Task<RefundClaimResult> ClaimAsync(
        Guid id,
        string tenantId,
        DateTimeOffset now,
        RefundRetryPolicy policy,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(policy);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        // Disposing the transaction without a commit rolls it back: every early return and every failure writes nothing.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var row = await SelectForUpdateAsync(connection, transaction, id, tenantId, cancellationToken);
        if (row is null)
        {
            return new RefundClaimResult.Skipped();
        }

        if (row.Status != RefundRequestStatus.Approved)
        {
            return new RefundClaimResult.NotApproved(row.Status);
        }

        if (row.NextAttemptAt is { } nextAttemptAt && nextAttemptAt > now)
        {
            return new RefundClaimResult.NotDue();
        }

        if (row.AttemptCount >= policy.MaxAttempts)
        {
            await UpdateRequestAsync(connection, transaction, id, tenantId, RefundRequestStatus.DeadLettered, now, null, cancellationToken);
            var deadLetterUpdated = await UpdateTicketAsync(
                connection, transaction, row.Refund, RefundExecutionAnswers.DeadLettered, now, cancellationToken);
            await InsertExecutionAsync(
                connection, transaction, row.Refund, row.AttemptCount, now, RefundRequestStatus.DeadLettered, null, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new RefundClaimResult.DeadLettered(row.Refund.TicketId, deadLetterUpdated, row.AttemptCount);
        }

        var attempt = row.AttemptCount + 1;
        await using (var claim = new NpgsqlCommand(ClaimSql, connection, transaction))
        {
            AddIdAndTenant(claim, id, tenantId);
            claim.Parameters.Add(new NpgsqlParameter<int> { TypedValue = attempt, NpgsqlDbType = NpgsqlDbType.Integer });
            claim.Parameters.Add(Timestamp(now));
            claim.Parameters.Add(Timestamp(policy.NextAttemptAt(now, attempt)));
            // The row is locked and was Approved, so the update always changes it.
            if (await claim.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("The locked Approved refund request was not claimed.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new RefundClaimResult.Claimed(attempt);
    }

    public async Task<RefundExecutionStoreResult> ExecuteAsync(
        Guid id,
        string tenantId,
        int attempt,
        Func<ApprovedRefund, CancellationToken, Task<RefundExecutionRecord>> execute,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        ArgumentNullException.ThrowIfNull(execute);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        // Disposing the transaction without a commit rolls it back: every early return and every failure writes nothing.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var row = await SelectForUpdateAsync(connection, transaction, id, tenantId, cancellationToken);
        if (row is null)
        {
            return new RefundExecutionStoreResult.Skipped();
        }

        if (row.Status != RefundRequestStatus.Approved)
        {
            return new RefundExecutionStoreResult.NotApproved(row.Status);
        }

        // Another run claimed the request since this attempt was claimed: that run owns it now.
        if (row.AttemptCount != attempt)
        {
            return new RefundExecutionStoreResult.Skipped();
        }

        var record = await execute(row.Refund, cancellationToken);
        ArgumentNullException.ThrowIfNull(record);
        record.Validate();

        await UpdateRequestAsync(
            connection, transaction, id, tenantId, record.Status, record.ExecutedAt, record.FailureCode, cancellationToken);
        var ticketUpdated = await UpdateTicketAsync(
            connection, transaction, row.Refund, record.TicketAnswer, record.ExecutedAt, cancellationToken);
        await InsertExecutionAsync(
            connection, transaction, row.Refund, attempt, record.ExecutedAt, record.Status, record.BackendResult,
            record.FailureCode, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new RefundExecutionStoreResult.Recorded(record.Status, row.Refund.TicketId, ticketUpdated);
    }

    private static async Task<LockedRequest?> SelectForUpdateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, string tenantId, CancellationToken cancellationToken)
    {
        await using var select = new NpgsqlCommand(SelectForUpdateSql, connection, transaction);
        AddIdAndTenant(select, id, tenantId);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? await ReadLockedAsync(reader, id, tenantId, cancellationToken) : null;
    }

    /// <summary>
    /// Reads the current row of <paramref name="reader"/> by column name, so the column order of the query does not
    /// matter. A missing column throws <see cref="IndexOutOfRangeException"/> instead of reading another column's value.
    /// An Approved row without an <c>approved_amount</c> (impossible after migration 0010) throws
    /// <see cref="InvalidOperationException"/>, so nothing is executed or recorded for it.
    /// </summary>
    internal static async Task<LockedRequest> ReadLockedAsync(
        NpgsqlDataReader reader, Guid id, string tenantId, CancellationToken cancellationToken)
    {
        var status = RefundRequestStatusText.Parse(reader.GetString(reader.GetOrdinal("status")));
        var amount = reader.GetDecimal(reader.GetOrdinal("amount"));
        var approvedAmountOrdinal = reader.GetOrdinal("approved_amount");
        decimal approvedAmount;
        if (!await reader.IsDBNullAsync(approvedAmountOrdinal, cancellationToken))
        {
            approvedAmount = reader.GetDecimal(approvedAmountOrdinal);
        }
        else if (status == RefundRequestStatus.Approved)
        {
            throw new InvalidOperationException($"The Approved refund request {id} has no approved amount.");
        }
        else
        {
            // Not Approved (Pending or Rejected): the request is never executed, so the amount is never sent.
            approvedAmount = amount;
        }

        var refund = new ApprovedRefund(
            id,
            tenantId,
            reader.GetGuid(reader.GetOrdinal("ticket_id")),
            reader.GetString(reader.GetOrdinal("requester_id")),
            reader.GetString(reader.GetOrdinal("order_id")),
            reader.GetFieldValue<string[]>(reader.GetOrdinal("payment_ids")),
            amount,
            reader.GetString(reader.GetOrdinal("currency")),
            RefundRequestKindText.Parse(reader.GetString(reader.GetOrdinal("kind")), id),
            approvedAmount);
        var nextAttemptAt = reader.GetOrdinal("next_attempt_at");
        return new LockedRequest(
            refund,
            status,
            reader.GetInt32(reader.GetOrdinal("attempt_count")),
            await reader.IsDBNullAsync(nextAttemptAt, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(nextAttemptAt));
    }

    private static async Task UpdateRequestAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid id,
        string tenantId,
        RefundRequestStatus status,
        DateTimeOffset executedAt,
        string? failureCode,
        CancellationToken cancellationToken)
    {
        await using var update = new NpgsqlCommand(UpdateRequestSql, connection, transaction);
        AddIdAndTenant(update, id, tenantId);
        update.Parameters.Add(Text(status.ToString()));
        update.Parameters.Add(Timestamp(executedAt));
        update.Parameters.Add(NullableText(failureCode));
        // The row is locked and was Approved, so the update always changes it.
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The locked Approved refund request was not updated.");
        }
    }

    // The ticket and its tenant come from the locked row. Returns whether a ticket row was updated.
    private static async Task<bool> UpdateTicketAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ApprovedRefund refund,
        string answer,
        DateTimeOffset answeredAt,
        CancellationToken cancellationToken)
    {
        await using var ticket = new NpgsqlCommand(UpdateTicketSql, connection, transaction);
        AddIdAndTenant(ticket, refund.TicketId, refund.TenantId);
        ticket.Parameters.Add(Text(answer));
        ticket.Parameters.Add(Timestamp(answeredAt));
        return await ticket.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    // The tenant, the request, the amount and the currency come from the locked row. The amount is the approved amount,
    // the one sent to the backend (rows before migration 0010 had approved = proposed).
    private static async Task InsertExecutionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ApprovedRefund refund,
        int attempt,
        DateTimeOffset recordedAt,
        RefundRequestStatus outcome,
        RefundBackendResult? backendResult,
        string? failureCode,
        CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand(InsertExecutionSql, connection, transaction);
        insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.CreateVersion7(), NpgsqlDbType = NpgsqlDbType.Uuid });
        insert.Parameters.Add(Text(refund.TenantId));
        insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = refund.Id, NpgsqlDbType = NpgsqlDbType.Uuid });
        insert.Parameters.Add(new NpgsqlParameter<int> { TypedValue = attempt, NpgsqlDbType = NpgsqlDbType.Integer });
        insert.Parameters.Add(Timestamp(recordedAt));
        insert.Parameters.Add(Text(outcome.ToString()));
        insert.Parameters.Add(NullableText(backendResult is { } result ? RefundBackendResultText.For(result) : null));
        insert.Parameters.Add(NullableText(failureCode));
        insert.Parameters.Add(new NpgsqlParameter<decimal> { TypedValue = refund.ApprovedAmount, NpgsqlDbType = NpgsqlDbType.Numeric });
        insert.Parameters.Add(Text(refund.Currency));
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddIdAndTenant(NpgsqlCommand command, Guid id, string tenantId)
    {
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(Text(tenantId));
    }

    private static NpgsqlParameter<string> Text(string value) => new() { TypedValue = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter NullableText(string? value) =>
        new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter<DateTimeOffset> Timestamp(DateTimeOffset value) =>
        new() { TypedValue = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    internal sealed record LockedRequest(
        ApprovedRefund Refund, RefundRequestStatus Status, int AttemptCount, DateTimeOffset? NextAttemptAt);
}
