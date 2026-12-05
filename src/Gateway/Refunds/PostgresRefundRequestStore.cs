using Npgsql;
using NpgsqlTypes;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// Reads and decides refund requests in PostgreSQL with parameterized SQL. The <c>refund_requests</c> and
/// <c>refund_decisions</c> tables come from the <c>SupportPilot.Database</c> migrations; this store never creates schema.
/// </summary>
public sealed class PostgresRefundRequestStore : IRefundRequestStore
{
    // Every row is read by column name (ReadAsync), never by position, so adding or reordering a column here cannot
    // shift another column's value.
    private const string Columns =
        "id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, decided_at, decided_by, kind, approved_amount";

    private const string ApprovedBySql = """
        COALESCE(
            (SELECT array_agg(d.approver ORDER BY d.decided_at, d.id)
             FROM refund_decisions d
             WHERE d.refund_request_id = r.id AND d.tenant_id = r.tenant_id AND d.action = 'Approve'),
            ARRAY[]::text[]) AS approved_by
        """;

    // The first approval's amount; an Approve row written before migration 0010 has none and approved the full amount.
    private const string ApprovedAmountSoFarSql = """
        (SELECT COALESCE(d.approved_amount, d.amount)
         FROM refund_decisions d
         WHERE d.refund_request_id = r.id AND d.tenant_id = r.tenant_id AND d.action = 'Approve'
         ORDER BY d.decided_at, d.id
         LIMIT 1) AS approved_amount_so_far
        """;

    private const string ListPendingSql = $"""
        SELECT {Columns}, {ApprovedBySql}, {ApprovedAmountSoFarSql}
        FROM refund_requests r
        WHERE tenant_id = $1 AND status = 'Pending'
        ORDER BY created_at, id
        LIMIT $2
        """;

    // The row lock serializes every decision on one request until its transaction ends.
    private const string SelectForUpdateSql = $"""
        SELECT {Columns}
        FROM refund_requests
        WHERE id = $1 AND tenant_id = $2
        FOR UPDATE
        """;

    // A legacy Approve row (before migration 0010) has no approved_amount: it approved the full amount. The tenant
    // filter is defence in depth: the request row was already read for this tenant.
    private const string ApproversSql = """
        SELECT approver, COALESCE(approved_amount, amount) AS approved_amount
        FROM refund_decisions
        WHERE refund_request_id = $1 AND tenant_id = $2 AND action = 'Approve'
        ORDER BY decided_at, id
        """;

    private const string UpdateSql = $"""
        UPDATE refund_requests
        SET status = $3, decided_by = $4, decided_at = $5, approved_amount = $6
        WHERE id = $1 AND tenant_id = $2 AND status = 'Pending'
        RETURNING {Columns}
        """;

    private const string InsertDecisionSql = """
        INSERT INTO refund_decisions
            (id, tenant_id, refund_request_id, action, approver, key_name, decided_at, amount, currency, resulting_status,
             approved_amount)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly RefundApprovalPolicy _policy;
    private readonly IRefundBalanceReader _balances;

    public PostgresRefundRequestStore(NpgsqlDataSource dataSource, RefundApprovalPolicy policy, IRefundBalanceReader balances)
    {
        _dataSource = dataSource;
        _policy = policy;
        _balances = balances;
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
            var soFar = reader.GetOrdinal("approved_amount_so_far");
            requests.Add(await ReadAsync(
                reader,
                reader.GetFieldValue<string[]>(reader.GetOrdinal("approved_by")),
                await reader.IsDBNullAsync(soFar, cancellationToken) ? null : reader.GetDecimal(soFar),
                cancellationToken));
        }

        return requests;
    }

    public async Task<RefundDecisionResult> DecideAsync(RefundDecisionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!Enum.IsDefined(command.Action))
        {
            throw new ArgumentException("The action must be Approve or Reject.", nameof(command));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(command.Approver, nameof(command));
        ArgumentException.ThrowIfNullOrWhiteSpace(command.KeyName, nameof(command));
        RefundDecisionRules.ThrowIfInvalidAmount(command.Action, command.Amount, nameof(command));

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        // Disposing the transaction without a commit rolls it back: every early return and every failure writes nothing.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        RefundRequestView? current;
        await using (var select = new NpgsqlCommand(SelectForUpdateSql, connection, transaction))
        {
            AddIdAndTenant(select, command.Id, command.TenantId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            current = await reader.ReadAsync(cancellationToken) ? await ReadAsync(reader, [], null, cancellationToken) : null;
        }

        if (current is null)
        {
            return new RefundDecisionResult.NotFound();
        }

        var approvedBy = new List<string>();
        decimal? firstApprovedAmount = null;
        await using (var approvers = new NpgsqlCommand(ApproversSql, connection, transaction))
        {
            AddIdAndTenant(approvers, command.Id, command.TenantId);
            await using var reader = await approvers.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                approvedBy.Add(reader.GetString(reader.GetOrdinal("approver")));
                firstApprovedAmount ??= reader.GetDecimal(reader.GetOrdinal("approved_amount"));
            }
        }

        // The threshold applies to the proposed amount, so a partial approval never lowers the required approvers.
        var required = _policy.RequiredApprovals(command.TenantId, current.Currency, current.Amount, current.Kind);
        var remaining = await ReadRemainingAsync(command, current, cancellationToken);
        var outcome = RefundDecisionRules.Decide(
            current.Status, approvedBy, required, command.Action, command.Approver, current.Amount, firstApprovedAmount, command.Amount,
            remaining);
        decimal? approvedAmount = command.Action == RefundAction.Approve ? command.Amount ?? current.Amount : null;

        RefundRequestView decided;
        switch (outcome)
        {
            case RefundDecisionOutcome.AlreadyDecided:
                return new RefundDecisionResult.AlreadyDecided(current.Status);
            case RefundDecisionOutcome.SameApprover:
                return new RefundDecisionResult.SameApprover();
            case RefundDecisionOutcome.AmountTooHigh:
                return new RefundDecisionResult.AmountTooHigh();
            case RefundDecisionOutcome.AmountDiffers:
                return new RefundDecisionResult.AmountDiffers();
            case RefundDecisionOutcome.AmountExceedsRemaining:
                return new RefundDecisionResult.AmountExceedsRemaining(remaining!.Value);
            case RefundDecisionOutcome.AwaitingSecondApproval:
                decided = current with { ApprovedBy = [.. approvedBy, command.Approver], ApprovedAmount = approvedAmount };
                break;
            default:
                var status = outcome == RefundDecisionOutcome.Approved ? RefundRequestStatus.Approved : RefundRequestStatus.Rejected;
                IReadOnlyList<string> finalApprovers = command.Action == RefundAction.Approve ? [.. approvedBy, command.Approver] : approvedBy;
                decided = await UpdateAsync(
                    connection, transaction, command, status, status == RefundRequestStatus.Approved ? approvedAmount : null,
                    finalApprovers, firstApprovedAmount, cancellationToken);
                break;
        }

        await using (var insert = new NpgsqlCommand(InsertDecisionSql, connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.CreateVersion7(), NpgsqlDbType = NpgsqlDbType.Uuid });
            insert.Parameters.Add(Text(command.TenantId));
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = command.Id, NpgsqlDbType = NpgsqlDbType.Uuid });
            insert.Parameters.Add(Text(command.Action.ToString()));
            insert.Parameters.Add(Text(command.Approver));
            insert.Parameters.Add(Text(command.KeyName));
            insert.Parameters.Add(Timestamp(command.DecidedAt));
            insert.Parameters.Add(new NpgsqlParameter<decimal> { TypedValue = current.Amount, NpgsqlDbType = NpgsqlDbType.Numeric });
            insert.Parameters.Add(Text(current.Currency));
            insert.Parameters.Add(Text(decided.Status.ToString()));
            // The amount this approval approved; NULL on a reject. amount above stays the proposed amount.
            insert.Parameters.Add(NullableNumeric(approvedAmount));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new RefundDecisionResult.Decided(decided);
    }

    /// <summary>
    /// What the order still has to refund, read from the live marketplace before an approval of a Pending request, while
    /// the row is locked; null for a reject or a decided request, which do not need it. An unknown balance throws
    /// <see cref="InvalidOperationException"/>, so the approval is never written without it.
    /// </summary>
    private async Task<decimal?> ReadRemainingAsync(
        RefundDecisionCommand command, RefundRequestView current, CancellationToken cancellationToken)
    {
        if (command.Action != RefundAction.Approve || current.Status != RefundRequestStatus.Pending)
        {
            return null;
        }

        var balance = await _balances.ReadAsync(command.TenantId, current, cancellationToken)
            ?? throw new InvalidOperationException("The refundable amount of the order is unknown.");
        return balance.RemainingAmount;
    }

    private static async Task<RefundRequestView> UpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        RefundDecisionCommand command,
        RefundRequestStatus status,
        decimal? approvedAmount,
        IReadOnlyList<string> approvedBy,
        decimal? firstApprovedAmount,
        CancellationToken cancellationToken)
    {
        await using var update = new NpgsqlCommand(UpdateSql, connection, transaction);
        AddIdAndTenant(update, command.Id, command.TenantId);
        update.Parameters.Add(Text(status.ToString()));
        update.Parameters.Add(Text(command.Approver));
        update.Parameters.Add(Timestamp(command.DecidedAt));
        // Set when the request becomes Approved; NULL when it is Rejected.
        update.Parameters.Add(NullableNumeric(approvedAmount));

        await using var reader = await update.ExecuteReaderAsync(cancellationToken);
        // The row is locked and was Pending, so the update always returns it.
        return await reader.ReadAsync(cancellationToken)
            ? await ReadAsync(reader, approvedBy, firstApprovedAmount, cancellationToken)
            : throw new InvalidOperationException("The locked Pending refund request was not updated.");
    }

    private static void AddIdAndTenant(NpgsqlCommand command, Guid id, string tenantId)
    {
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(Text(tenantId));
    }

    private static NpgsqlParameter<string> Text(string value) => new() { TypedValue = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter NullableNumeric(decimal? value) =>
        new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Numeric };

    private static NpgsqlParameter<DateTimeOffset> Timestamp(DateTimeOffset value) =>
        new() { TypedValue = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    /// <summary>
    /// Reads the current row of <paramref name="reader"/> by column name, so the column order of the query does not
    /// matter. A missing column throws <see cref="IndexOutOfRangeException"/> instead of reading another column's value.
    /// The view's approved amount is the row's <c>approved_amount</c>, or <paramref name="approvedAmountSoFar"/> (the
    /// first approval's amount) while the row has none.
    /// </summary>
    internal static async Task<RefundRequestView> ReadAsync(
        NpgsqlDataReader reader, IReadOnlyList<string> approvedBy, decimal? approvedAmountSoFar, CancellationToken cancellationToken)
    {
        var id = reader.GetGuid(reader.GetOrdinal("id"));
        var decidedAt = reader.GetOrdinal("decided_at");
        var decidedBy = reader.GetOrdinal("decided_by");
        var approvedAmount = reader.GetOrdinal("approved_amount");
        return new RefundRequestView(
            id,
            reader.GetGuid(reader.GetOrdinal("ticket_id")),
            reader.GetString(reader.GetOrdinal("requester_id")),
            reader.GetString(reader.GetOrdinal("order_id")),
            reader.GetFieldValue<string[]>(reader.GetOrdinal("payment_ids")),
            reader.GetDecimal(reader.GetOrdinal("amount")),
            reader.GetString(reader.GetOrdinal("currency")),
            reader.GetString(reader.GetOrdinal("reason")),
            RefundRequestStatusText.Parse(reader.GetString(reader.GetOrdinal("status"))),
            RefundRequestKindText.Parse(reader.GetString(reader.GetOrdinal("kind")), id),
            reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at")),
            await reader.IsDBNullAsync(decidedAt, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(decidedAt),
            await reader.IsDBNullAsync(decidedBy, cancellationToken) ? null : reader.GetString(decidedBy),
            approvedBy,
            await reader.IsDBNullAsync(approvedAmount, cancellationToken) ? approvedAmountSoFar : reader.GetDecimal(approvedAmount));
    }
}
