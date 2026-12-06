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
/// the live remainder from the shared refund ledger, which already holds every executed refund, so Executed requests are
/// not subtracted here (they would count twice). Approved requests are: they reserve an amount (waiting, claimed or
/// retrying) that the ledger does not hold until they execute. So the proposal is reduced by the approved amounts of the
/// Approved requests of the same tenant, order and currency: only the remainder is proposed, and nothing when nothing
/// is left. Requests in another currency do not count; Failed, DeadLettered, Rejected and Executed requests do not
/// reduce it. A request executed between the McpServer's read and this save is counted by neither, so that proposal
/// can be too high by its amount; the Gateway's remaining-amount cap and the writer's re-check still stop any
/// over-refund. The schema comes from the <c>SupportPilot.Database</c> migrations; this store never creates it.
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

    // What the executor is about to refund on the order and the ledger does not hold yet: the approved amounts of the
    // Approved requests. Only requests in the proposal's currency count, as in the Gateway's order-total queries.
    private const string ReservedAmountSql = """
        SELECT COALESCE(SUM(COALESCE(approved_amount, amount)), 0)
        FROM refund_requests
        WHERE tenant_id = $1 AND order_id = $2 AND currency = $3 AND status = 'Approved'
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
            var taken = await ReadReservedAmountAsync(
                connection, transaction, tenantId, refund.OrderId, refund.Currency, cancellationToken);
            if (refund.Amount - taken <= 0)
            {
                // Approved refunds already cover the order: no request, and the customer is not told one was sent.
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

    private static async Task<decimal> ReadReservedAmountAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string tenantId, string orderId, string currency,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReservedAmountSql, connection, transaction);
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
