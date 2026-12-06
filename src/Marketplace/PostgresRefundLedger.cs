using Npgsql;
using NpgsqlTypes;

namespace SupportPilot.Marketplace;

/// <summary>
/// Reads the refund ledger (<c>marketplace_payment_refunds</c>, migration 0012) with one parameterized query per call.
/// It reads no other table, so it runs under the least-privilege <c>supportpilot_marketplace_reader</c> role.
/// </summary>
public sealed class PostgresRefundLedger : IRefundLedgerReader
{
    private const string SelectSql = """
        SELECT payment_id, refunded_amount FROM marketplace_payment_refunds WHERE tenant_id = $1 AND payment_id = ANY($2)
        """;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresRefundLedger(NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _dataSource = dataSource;
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetRefundedAmountsAsync(
        string tenantId, IReadOnlyCollection<string> paymentIds, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(paymentIds);
        cancellationToken.ThrowIfCancellationRequested();

        if (paymentIds.Count == 0)
        {
            return new Dictionary<string, decimal>(StringComparer.Ordinal);
        }

        await using var command = _dataSource.CreateCommand(SelectSql);
        return await ExecuteAsync(command, tenantId, paymentIds, cancellationToken);
    }

    /// <summary>The ledger rows of <paramref name="paymentIds"/> in the tenant, read in the caller's transaction.</summary>
    internal static async Task<IReadOnlyDictionary<string, decimal>> ReadAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string tenantId, IReadOnlyCollection<string> paymentIds,
        CancellationToken cancellationToken)
    {
        if (paymentIds.Count == 0)
        {
            return new Dictionary<string, decimal>(StringComparer.Ordinal);
        }

        await using var command = new NpgsqlCommand(SelectSql, connection, transaction);
        return await ExecuteAsync(command, tenantId, paymentIds, cancellationToken);
    }

    private static async Task<IReadOnlyDictionary<string, decimal>> ExecuteAsync(
        NpgsqlCommand command, string tenantId, IReadOnlyCollection<string> paymentIds, CancellationToken cancellationToken)
    {
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<string[]>
        {
            TypedValue = [.. paymentIds],
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
        });

        var amounts = new Dictionary<string, decimal>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            amounts[reader.GetString(0)] = reader.GetDecimal(1);
        }

        return amounts;
    }
}
