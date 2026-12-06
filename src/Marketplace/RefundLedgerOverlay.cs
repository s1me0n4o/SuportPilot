namespace SupportPilot.Marketplace;

/// <summary>
/// The live view of seed records under the refund ledger, shared by <see cref="LedgerMarketplace"/> (the reads) and
/// <see cref="PostgresRefundLedgerWriter"/> (the state a refund is checked against), so both see the same records.
/// </summary>
internal static class RefundLedgerOverlay
{
    /// <summary>
    /// The live payment: its refunded amount is the seed's plus <paramref name="ledgerAmount"/>. A payment refunded in
    /// full becomes <see cref="PaymentStatus.Refunded"/> with its hold and release fields cleared, as
    /// <see cref="InMemoryMarketplace"/> does; one refunded in part keeps its status and fields.
    /// </summary>
    /// <exception cref="InvalidOperationException">The ledger refunds more than the payment's remaining amount.</exception>
    public static Payment Apply(Payment seed, decimal? ledgerAmount)
    {
        if (ledgerAmount is not { } amount)
        {
            return seed;
        }

        var refundedAmount = seed.RefundedAmount + amount;
        if (amount <= 0 || refundedAmount > seed.Amount)
        {
            // Never clamp or fall back to the seed: a ledger that disagrees with the seed is a backend error.
            throw new InvalidOperationException("The refund ledger does not match the marketplace seed.");
        }

        return refundedAmount == seed.Amount
            ? seed with
            {
                Status = PaymentStatus.Refunded,
                HoldReason = null,
                ExpectedReleaseAt = null,
                ReleasedAt = null,
                RefundedAmount = refundedAmount,
            }
            : seed with { RefundedAmount = refundedAmount };
    }

    /// <summary>The live payments of <paramref name="seeds"/>, in the same order.</summary>
    public static Payment[] Apply(IEnumerable<Payment> seeds, IReadOnlyDictionary<string, decimal> ledger) =>
        seeds.Select(payment => Apply(payment, ledger.TryGetValue(payment.Id, out var amount) ? amount : null)).ToArray();

    /// <summary>
    /// The live order: <see cref="OrderStatus.Cancelled"/> when at least one of its payments has a ledger row and every
    /// one of them is live <see cref="PaymentStatus.Refunded"/>; otherwise the seed order.
    /// </summary>
    /// <param name="seed">The seed order.</param>
    /// <param name="livePayments">Every live payment of the order.</param>
    /// <param name="ledger">The ledger amounts, covering at least the order's payments.</param>
    public static Order Apply(Order seed, IReadOnlyCollection<Payment> livePayments, IReadOnlyDictionary<string, decimal> ledger) =>
        livePayments.Any(payment => ledger.ContainsKey(payment.Id))
        && livePayments.All(payment => payment.Status == PaymentStatus.Refunded)
            ? seed with { Status = OrderStatus.Cancelled }
            : seed;
}
