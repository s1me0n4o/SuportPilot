using Npgsql;
using NpgsqlTypes;

namespace SupportPilot.Marketplace;

/// <summary>
/// Refunds through the shared refund ledger in PostgreSQL (migration 0012), over the <see cref="MarketplaceData"/> seed.
/// The ledger, the idempotency records and the highest fencing token are shared by every process on the database and
/// survive a restart, so this is not an <see cref="IProcessLocalRefundWriter"/>. It implements the full idempotency and
/// fencing contract of <see cref="IMarketplaceRefundWriter"/>, with the eligibility rules of <see cref="RefundPlanner"/>.
/// </summary>
/// <remarks>
/// Every refund is one transaction: it locks the single fencing row (which serializes all refunds), checks and raises the
/// fencing token, checks the idempotency record, reads the ledger rows of the order's payments, lays them over the seed
/// as <see cref="LedgerMarketplace"/> does, plans the refund and writes the ledger rows and the record. A refusal commits
/// only the raised fencing token; a fenced call and an exception roll back everything.
/// </remarks>
public sealed class PostgresRefundLedgerWriter : IMarketplaceRefundWriter
{
    private const string LockFencingSql = "SELECT highest_token FROM marketplace_refund_fencing WHERE id = 1 FOR UPDATE";

    private const string RaiseFencingSql = """
        UPDATE marketplace_refund_fencing SET highest_token = GREATEST(COALESCE(highest_token, $1), $1) WHERE id = 1
        """;

    private const string SelectRecordSql = """
        SELECT order_id, requester_id, payment_ids, amount, currency, kind
        FROM marketplace_refund_records WHERE tenant_id = $1 AND idempotency_key = $2
        """;

    private const string UpsertLedgerSql = """
        INSERT INTO marketplace_payment_refunds (tenant_id, payment_id, refunded_amount, updated_at)
        VALUES ($1, $2, $3, now())
        ON CONFLICT (tenant_id, payment_id) DO UPDATE SET refunded_amount = EXCLUDED.refunded_amount, updated_at = EXCLUDED.updated_at
        """;

    private const string InsertRecordSql = """
        INSERT INTO marketplace_refund_records
            (tenant_id, idempotency_key, order_id, requester_id, payment_ids, amount, currency, kind, recorded_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, now())
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly MarketplaceData _data;

    public PostgresRefundLedgerWriter(NpgsqlDataSource dataSource, MarketplaceData data)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(data);
        _dataSource = dataSource;
        _data = data;
    }

    public Task<PaymentRefundResult> RefundPaymentsAsync(PaymentRefund refund, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refund);
        ArgumentException.ThrowIfNullOrWhiteSpace(refund.TenantId, nameof(refund));
        ArgumentException.ThrowIfNullOrWhiteSpace(refund.IdempotencyKey, nameof(refund));
        ArgumentException.ThrowIfNullOrWhiteSpace(refund.OrderId, nameof(refund));
        ArgumentException.ThrowIfNullOrWhiteSpace(refund.RequesterId, nameof(refund));
        if (refund.FencingToken is { } fencingToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fencingToken, nameof(refund));
        }

        // Checked before a connection is opened, so a cancelled call never touches the database.
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<PaymentRefundResult>(cancellationToken)
            : RefundAsync(refund, cancellationToken);
    }

    private async Task<PaymentRefundResult> RefundAsync(PaymentRefund refund, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        // Disposing the transaction without a commit rolls it back, so an exception leaves nothing behind.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // 1. The fencing row lock serializes every refund on the backend.
        long? highest;
        await using (var lockFencing = new NpgsqlCommand(LockFencingSql, connection, transaction))
        {
            var value = await lockFencing.ExecuteScalarAsync(cancellationToken)
                ?? throw new InvalidOperationException("The marketplace refund fencing row is missing.");
            highest = value is DBNull ? null : (long)value;
        }

        // 2. A fenced call never replays, never refunds and leaves the records unchanged.
        if (highest is { } seen && (refund.FencingToken is not { } token || token < seen))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new PaymentRefundResult.Fenced();
        }

        if (refund.FencingToken is { } current)
        {
            // Raised even when the call is refused below: a refusal commits only this.
            await using var raise = new NpgsqlCommand(RaiseFencingSql, connection, transaction);
            raise.Parameters.Add(new NpgsqlParameter<long> { TypedValue = current, NpgsqlDbType = NpgsqlDbType.Bigint });
            await raise.ExecuteNonQueryAsync(cancellationToken);
        }

        var result = await PlanAndApplyAsync(connection, transaction, refund, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<PaymentRefundResult> PlanAndApplyAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, PaymentRefund refund, CancellationToken cancellationToken)
    {
        // As in InMemoryMarketplace, a malformed refund is refused before the idempotency records are read.
        if (!RefundPlanner.IsWellFormed(refund))
        {
            return Refused(PaymentRefundRefusal.InvalidRequest);
        }

        // 3. The idempotency record: the same payload replays, another payload is a conflict.
        if (await ReadRecordAsync(connection, transaction, refund, cancellationToken) is { } earlier)
        {
            return RefundIdempotency.SamePayload(earlier, refund)
                ? new PaymentRefundResult.Refunded(earlier.PaymentIds, earlier.Amount, earlier.Currency, Replayed: true)
                : Refused(PaymentRefundRefusal.IdempotencyConflict);
        }

        // 4. The live state of the order and the listed payments: the seed with the tenant's ledger rows laid over it.
        var tenant = _data.Tenants.GetValueOrDefault(refund.TenantId);
        var seedOrder = tenant?.Orders.GetValueOrDefault(refund.OrderId);
        var seedPayments = tenant is null
            ? []
            : tenant.Payments.Values
                .Where(payment => (seedOrder is not null && string.Equals(payment.OrderId, seedOrder.Id, StringComparison.Ordinal))
                    || refund.PaymentIds.Contains(payment.Id, StringComparer.Ordinal))
                .ToArray();
        var ledger = await PostgresRefundLedger.ReadAsync(
            connection, transaction, refund.TenantId, seedPayments.Select(payment => payment.Id).ToArray(), cancellationToken);
        var livePayments = RefundLedgerOverlay.Apply(seedPayments, ledger);
        var liveOrder = seedOrder is null
            ? null
            : RefundLedgerOverlay.Apply(
                seedOrder,
                livePayments.Where(payment => string.Equals(payment.OrderId, seedOrder.Id, StringComparison.Ordinal)).ToArray(),
                ledger);

        // 5. The same rules as every other writer.
        var plan = RefundPlanner.Plan(
            refund,
            liveOrder,
            livePayments.ToDictionary(payment => payment.Id, StringComparer.Ordinal),
            tenant?.Disputes.Values ?? []);
        if (plan.Refusal is { } refusal)
        {
            return Refused(refusal);
        }

        // 6. The ledger holds what was refunded since the seed; the order's Cancelled status follows from it.
        var seedById = seedPayments.ToDictionary(payment => payment.Id, StringComparer.Ordinal);
        foreach (var payment in plan.ChangedPayments)
        {
            await using var upsert = new NpgsqlCommand(UpsertLedgerSql, connection, transaction);
            upsert.Parameters.Add(Text(refund.TenantId));
            upsert.Parameters.Add(Text(payment.Id));
            upsert.Parameters.Add(Numeric(payment.RefundedAmount - seedById[payment.Id].RefundedAmount));
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insert = new NpgsqlCommand(InsertRecordSql, connection, transaction))
        {
            insert.Parameters.Add(Text(refund.TenantId));
            insert.Parameters.Add(Text(refund.IdempotencyKey));
            insert.Parameters.Add(Text(refund.OrderId));
            insert.Parameters.Add(Text(refund.RequesterId));
            insert.Parameters.Add(new NpgsqlParameter<string[]>
            {
                TypedValue = [.. refund.PaymentIds],
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            });
            insert.Parameters.Add(Numeric(refund.Amount));
            insert.Parameters.Add(Text(refund.Currency));
            insert.Parameters.Add(Text(refund.Kind.ToString()));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        return new PaymentRefundResult.Refunded(
            Array.AsReadOnly(refund.PaymentIds.ToArray()), refund.Amount, refund.Currency, Replayed: false);
    }

    private static async Task<PaymentRefund?> ReadRecordAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, PaymentRefund refund, CancellationToken cancellationToken)
    {
        await using var select = new NpgsqlCommand(SelectRecordSql, connection, transaction);
        select.Parameters.Add(Text(refund.TenantId));
        select.Parameters.Add(Text(refund.IdempotencyKey));
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new PaymentRefund(
            refund.TenantId,
            refund.IdempotencyKey,
            reader.GetString(0),
            reader.GetString(1),
            Array.AsReadOnly(reader.GetFieldValue<string[]>(2)),
            reader.GetDecimal(3),
            reader.GetString(4),
            Kind: Enum.Parse<PaymentRefundKind>(reader.GetString(5)));
    }

    private static PaymentRefundResult Refused(PaymentRefundRefusal reason) => new PaymentRefundResult.Refused(reason);

    private static NpgsqlParameter<string> Text(string value) => new() { TypedValue = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter<decimal> Numeric(decimal value) => new() { TypedValue = value, NpgsqlDbType = NpgsqlDbType.Numeric };
}
