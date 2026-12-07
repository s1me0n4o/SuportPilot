namespace SupportPilot.Marketplace;

/// <summary>
/// Read access to the shared refund ledger: how much has been refunded per payment since the seed, per tenant.
/// </summary>
public interface IRefundLedgerReader
{
    /// <summary>
    /// The ledger amount of each of <paramref name="paymentIds"/> in the tenant <paramref name="tenantId"/>, by payment id
    /// (ordinal). A payment without a ledger row is absent from the result. Only that tenant's rows are read.
    /// </summary>
    Task<IReadOnlyDictionary<string, decimal>> GetRefundedAmountsAsync(
        string tenantId, IReadOnlyCollection<string> paymentIds, CancellationToken cancellationToken);
}
