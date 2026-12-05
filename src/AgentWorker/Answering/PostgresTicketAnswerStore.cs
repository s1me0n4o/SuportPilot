using Npgsql;
using NpgsqlTypes;
using SupportPilot.AgentWorker.Refunds;
using SupportPilot.Shared.Refunds;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// Reads tickets (tenant, requester, status, subject and body) and stores answers in PostgreSQL with parameterized SQL.
/// An answer and its refund proposal are stored in one transaction: the proposal becomes a Pending
/// <c>refund_requests</c> row whose tenant, ticket and requester come from the stored ticket row. The McpServer proposes
/// from the seed, which knows no refund made since, so the proposal is reduced here by what earlier requests of the same
/// tenant, order and currency already refunded (Executed) or reserved (Approved, not executed yet: waiting, claimed or
/// retrying), by their approved amounts: only the remainder is proposed, and nothing when nothing is left. Requests in
/// another currency do not count. Failed, DeadLettered and Rejected requests free their amount. This subtraction must be
/// removed in the same change that makes the McpServer read a shared live store: its proposals would then already be
/// the live remainder, and the Executed amounts would be subtracted twice. The schema comes from the
/// <c>SupportPilot.Database</c> migrations; this store never creates it.
/// </summary>
public sealed class PostgresTicketAnswerStore : ITicketAnswerStore
{
    private const string SelectSql = "SELECT tenant_id, requester_id, status, subject, body FROM tickets WHERE id = $1 AND tenant_id = $2";

    private const string SaveAnswerSql = """
        UPDATE tickets SET status = 'Answered', answer = $3, answered_at = $4
        WHERE id = $1 AND tenant_id = $2 AND status = 'Pending'
        """;

    // The request's tenant, ticket and requester are copied from the stored ticket row, never from the proposal.
    private const string InsertRefundRequestSql = """
        INSERT INTO refund_requests (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, kind)
        SELECT $3, t.tenant_id, t.id, t.requester_id, $4, $5, $6, $7, $8, 'Pending', $9, $10
        FROM tickets t WHERE t.id = $1 AND t.tenant_id = $2
        ON CONFLICT (tenant_id, order_id) WHERE status = 'Pending' DO NOTHING
        """;

    // What the executor has already refunded on the order or is about to: an Executed request refunded its approved
    // amount (before migration 0010, its whole amount), and an Approved one has reserved it. Only requests in the
    // proposal's currency count, as in the Gateway's order-total queries.
    private const string RefundedOrReservedAmountSql = """
        SELECT COALESCE(SUM(COALESCE(approved_amount, amount)), 0)
        FROM refund_requests
        WHERE tenant_id = $1 AND order_id = $2 AND currency = $3 AND status IN ('Executed', 'Approved')
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresTicketAnswerStore(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<StoredTicket?> GetAsync(Guid ticketId, string tenantId, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(SelectSql);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId, NpgsqlDbType = NpgsqlDbType.Text });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new StoredTicket(
            reader.GetString(0),
            reader.GetString(1),
            TicketStatusText.Parse(reader.GetString(2)),
            reader.GetString(3),
            reader.GetString(4));
    }

    public async Task<AnswerSaveResult> SaveAnswerAsync(
        Guid ticketId,
        string tenantId,
        string answer,
        RefundProposal? refund,
        DateTimeOffset answeredAt,
        CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        // Disposing the transaction without a commit rolls it back, so any exception leaves nothing behind.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var nothingLeft = false;
        if (refund is not null)
        {
            var taken = await ReadRefundedOrReservedAmountAsync(
                connection, transaction, tenantId, refund.OrderId, refund.Currency, cancellationToken);
            if (refund.Amount - taken <= 0)
            {
                // Earlier refunds, executed or approved, already cover the order: no request, and the customer is not told
                // one was sent.
                nothingLeft = true;
                answer = AgentTicketAnswerer.HandOffAnswer;
                refund = null;
            }
            else if (taken > 0)
            {
                refund = refund with { Amount = refund.Amount - taken };
            }
        }

        await using (var update = new NpgsqlCommand(SaveAnswerSql, connection, transaction))
        {
            AddTicketAndTenant(update, ticketId, tenantId);
            update.Parameters.Add(new NpgsqlParameter<string> { TypedValue = answer, NpgsqlDbType = NpgsqlDbType.Text });
            update.Parameters.Add(Timestamp(answeredAt));

            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return AnswerSaveResult.NotSaved;
            }
        }

        var result = nothingLeft ? AnswerSaveResult.NothingLeftToRefund : AnswerSaveResult.Saved;
        if (refund is not null)
        {
            await using var insert = new NpgsqlCommand(InsertRefundRequestSql, connection, transaction);
            AddTicketAndTenant(insert, ticketId, tenantId);
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.CreateVersion7(), NpgsqlDbType = NpgsqlDbType.Uuid });
            insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = refund.OrderId, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter<string[]>
            {
                TypedValue = [.. refund.PaymentIds],
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            });
            insert.Parameters.Add(new NpgsqlParameter<decimal> { TypedValue = refund.Amount, NpgsqlDbType = NpgsqlDbType.Numeric });
            insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = refund.Currency, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = refund.Reason, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(Timestamp(answeredAt));
            insert.Parameters.Add(new NpgsqlParameter<string>
            {
                TypedValue = RefundRequestKindText.ToStored(refund.Kind),
                NpgsqlDbType = NpgsqlDbType.Text,
            });

            result = await insert.ExecuteNonQueryAsync(cancellationToken) == 1
                ? AnswerSaveResult.SavedWithRefundRequest
                : AnswerSaveResult.RefundAlreadyPending;
        }

        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<decimal> ReadRefundedOrReservedAmountAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string tenantId, string orderId, string currency,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(RefundedOrReservedAmountSql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = orderId, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = currency, NpgsqlDbType = NpgsqlDbType.Text });
        return (decimal)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static void AddTicketAndTenant(NpgsqlCommand command, Guid ticketId, string tenantId)
    {
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId, NpgsqlDbType = NpgsqlDbType.Text });
    }

    private static NpgsqlParameter<DateTimeOffset> Timestamp(DateTimeOffset value) => new()
    {
        TypedValue = value.ToUniversalTime(),
        NpgsqlDbType = NpgsqlDbType.TimestampTz,
    };
}
