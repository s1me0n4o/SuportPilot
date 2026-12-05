using SupportPilot.Marketplace;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// What the marketplace has already refunded on a request's order, read from its live state (the state the executor
/// refunds against, never the seed). <see cref="RefundedAmount"/> is the sum already refunded over every payment of the
/// order; <see cref="RemainingAmount"/> is what is still refundable on the request's listed payments, so it is the
/// most the marketplace would refund on the request's payments.
/// </summary>
public sealed record RefundBalance(decimal RefundedAmount, decimal RemainingAmount)
{
    /// <summary>
    /// What an approval may still approve: <see cref="RemainingAmount"/> less <paramref name="reservedAmount"/> (the
    /// approved amounts of the order's other requests that are not executed yet), never below zero.
    /// </summary>
    public decimal RemainingAfter(decimal reservedAmount) => Math.Max(0m, RemainingAmount - reservedAmount);
}

/// <summary>Reads a refund request's <see cref="RefundBalance"/>.</summary>
public interface IRefundBalanceReader
{
    /// <summary>
    /// The balance of <paramref name="request"/>'s order for <paramref name="tenantId"/>, or null when it is unknown:
    /// the order, one of the listed payments or a payment in the request's currency cannot be found. A backend failure
    /// propagates.
    /// </summary>
    Task<RefundBalance?> ReadAsync(string tenantId, RefundRequestView request, CancellationToken cancellationToken);
}

/// <summary>Reads the balance from the <see cref="IMarketplaceReader"/> the Gateway's executor refunds against.</summary>
public sealed class MarketplaceRefundBalanceReader : IRefundBalanceReader
{
    private readonly IMarketplaceReader _marketplace;

    public MarketplaceRefundBalanceReader(IMarketplaceReader marketplace)
    {
        _marketplace = marketplace;
    }

    public async Task<RefundBalance?> ReadAsync(string tenantId, RefundRequestView request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var payments = await _marketplace.GetOrderPaymentsAsync(tenantId, request.OrderId, cancellationToken);
        // Amounts in another currency cannot be added up or compared with the request's amount.
        if (payments.Count == 0 || payments.Any(payment => payment.Currency != request.Currency))
        {
            return null;
        }

        var remaining = 0m;
        foreach (var id in request.PaymentIds.Distinct(StringComparer.Ordinal))
        {
            var payment = payments.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
            if (payment is null)
            {
                return null;
            }

            remaining += payment.RemainingAmount;
        }

        return request.PaymentIds.Count == 0 ? null : new RefundBalance(payments.Sum(payment => payment.RefundedAmount), remaining);
    }
}
