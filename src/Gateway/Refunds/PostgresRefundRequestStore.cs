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
    private const string Columns =
        "id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, decided_at, decided_by, kind";

    private const string ApprovedBySql = """
        COALESCE(
            (SELECT array_agg(d.approver ORDER BY d.decided_at, d.id)
             FROM refund_decisions d
             WHERE d.refund_request_id = r.id AND d.action = 'Approve'),
            ARRAY[]::text[])
        """;

    private const string ListPendingSql = $"""
        SELECT {Columns}, {ApprovedBySql}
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

    private const string ApproversSql = """
        SELECT approver
        FROM refund_decisions
        WHERE refund_request_id = $1 AND action = 'Approve'
        ORDER BY decided_at, id
        """;

    private const string UpdateSql = $"""
        UPDATE refund_requests
        SET status = $3, decided_by = $4, decided_at = $5
        WHERE id = $1 AND tenant_id = $2 AND status = 'Pending'
        RETURNING {Columns}
        """;

    private const string InsertDecisionSql = """
        INSERT INTO refund_decisions
            (id, tenant_id, refund_request_id, action, approver, key_name, decided_at, amount, currency, resulting_status)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly RefundApprovalPolicy _policy;

    public PostgresRefundRequestStore(NpgsqlDataSource dataSource, RefundApprovalPolicy policy)
    {
        _dataSource = dataSource;
        _policy = policy;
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
            requests.Add(await ReadAsync(reader, reader.GetFieldValue<string[]>(13), cancellationToken));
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

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        // Disposing the transaction without a commit rolls it back: every early return and every failure writes nothing.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        RefundRequestView? current;
        await using (var select = new NpgsqlCommand(SelectForUpdateSql, connection, transaction))
        {
            AddIdAndTenant(select, command.Id, command.TenantId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            current = await reader.ReadAsync(cancellationToken) ? await ReadAsync(reader, [], cancellationToken) : null;
        }

        if (current is null)
        {
            return new RefundDecisionResult.NotFound();
        }

        var approvedBy = new List<string>();
        await using (var approvers = new NpgsqlCommand(ApproversSql, connection, transaction))
        {
            approvers.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = command.Id, NpgsqlDbType = NpgsqlDbType.Uuid });
            await using var reader = await approvers.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                approvedBy.Add(reader.GetString(0));
            }
        }

        var required = _policy.RequiredApprovals(command.TenantId, current.Currency, current.Amount, current.Kind);
        var outcome = RefundDecisionRules.Decide(current.Status, approvedBy, required, command.Action, command.Approver);

        RefundRequestView decided;
        switch (outcome)
        {
            case RefundDecisionOutcome.AlreadyDecided:
                return new RefundDecisionResult.AlreadyDecided(current.Status);
            case RefundDecisionOutcome.SameApprover:
                return new RefundDecisionResult.SameApprover();
            case RefundDecisionOutcome.AwaitingSecondApproval:
                decided = current with { ApprovedBy = [.. approvedBy, command.Approver] };
                break;
            default:
                var status = outcome == RefundDecisionOutcome.Approved ? RefundRequestStatus.Approved : RefundRequestStatus.Rejected;
                IReadOnlyList<string> finalApprovers = command.Action == RefundAction.Approve ? [.. approvedBy, command.Approver] : approvedBy;
                decided = await UpdateAsync(connection, transaction, command, status, finalApprovers, cancellationToken);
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
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new RefundDecisionResult.Decided(decided);
    }

    private static async Task<RefundRequestView> UpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        RefundDecisionCommand command,
        RefundRequestStatus status,
        IReadOnlyList<string> approvedBy,
        CancellationToken cancellationToken)
    {
        await using var update = new NpgsqlCommand(UpdateSql, connection, transaction);
        AddIdAndTenant(update, command.Id, command.TenantId);
        update.Parameters.Add(Text(status.ToString()));
        update.Parameters.Add(Text(command.Approver));
        update.Parameters.Add(Timestamp(command.DecidedAt));

        await using var reader = await update.ExecuteReaderAsync(cancellationToken);
        // The row is locked and was Pending, so the update always returns it.
        return await reader.ReadAsync(cancellationToken)
            ? await ReadAsync(reader, approvedBy, cancellationToken)
            : throw new InvalidOperationException("The locked Pending refund request was not updated.");
    }

    private static void AddIdAndTenant(NpgsqlCommand command, Guid id, string tenantId)
    {
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(Text(tenantId));
    }

    private static NpgsqlParameter<string> Text(string value) => new() { TypedValue = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter<DateTimeOffset> Timestamp(DateTimeOffset value) =>
        new() { TypedValue = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    private static async Task<RefundRequestView> ReadAsync(
        NpgsqlDataReader reader, IReadOnlyList<string> approvedBy, CancellationToken cancellationToken) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetFieldValue<string[]>(4),
        reader.GetDecimal(5),
        reader.GetString(6),
        reader.GetString(7),
        RefundRequestStatusText.Parse(reader.GetString(8)),
        RefundRequestKindText.Parse(reader.GetString(12), reader.GetGuid(0)),
        reader.GetFieldValue<DateTimeOffset>(9),
        await reader.IsDBNullAsync(10, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(10),
        await reader.IsDBNullAsync(11, cancellationToken) ? null : reader.GetString(11),
        approvedBy);
}
