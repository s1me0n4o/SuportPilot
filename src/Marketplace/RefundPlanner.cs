using System.Text.RegularExpressions;

namespace SupportPilot.Marketplace;

/// <summary>
/// The eligibility rules and the fill of one <see cref="PaymentRefund"/>, shared by every
/// <see cref="IMarketplaceRefundWriter"/> so they exist exactly once. Pure: it reads only its arguments and changes
/// nothing. Fencing and idempotency stay with each caller, which runs them before <see cref="Plan"/>; a caller that
/// checks idempotency calls <see cref="IsWellFormed"/> first, so a malformed refund is refused before a replay.
/// </summary>
internal static partial class RefundPlanner
{
    /// <summary>
    /// At least one payment id, none blank or repeated, a positive amount with at most two decimal places, a three-letter
    /// currency and a defined kind.
    /// </summary>
    public static bool IsWellFormed(PaymentRefund refund) =>
        Enum.IsDefined(refund.Kind)
        && refund.PaymentIds is { Count: > 0 } paymentIds
        && paymentIds.All(paymentId => !string.IsNullOrWhiteSpace(paymentId))
        && paymentIds.Distinct(StringComparer.Ordinal).Count() == paymentIds.Count
        && refund.Amount > 0
        && refund.Amount == decimal.Round(refund.Amount, 2)
        && refund.Currency is not null
        && CurrencyPattern().IsMatch(refund.Currency);

    /// <summary>
    /// Checks <paramref name="refund"/> against the live records, in this order: well-formed, order found, client, order
    /// status for the kind, clawback dispute, payment ownership and status, currency, remaining amount. Then it fills the
    /// amount in the listed order: each payment takes the smaller of its remaining amount and what is still to refund.
    /// </summary>
    /// <param name="refund">The refund; its tenant is the caller's concern.</param>
    /// <param name="order">The live order of <c>refund.OrderId</c> in the refund's tenant, or null when there is none.</param>
    /// <param name="payments">
    /// The tenant's live payments by id: at least every listed payment that exists and every payment of the order.
    /// </param>
    /// <param name="disputes">The tenant's dispute records (or only the order's).</param>
    public static RefundPlan Plan(
        PaymentRefund refund, Order? order, IReadOnlyDictionary<string, Payment> payments, IEnumerable<Dispute> disputes)
    {
        ArgumentNullException.ThrowIfNull(refund);
        ArgumentNullException.ThrowIfNull(payments);
        ArgumentNullException.ThrowIfNull(disputes);

        if (!IsWellFormed(refund))
        {
            return RefundPlan.Refuse(PaymentRefundRefusal.InvalidRequest);
        }

        if (order is null)
        {
            return RefundPlan.Refuse(PaymentRefundRefusal.OrderNotFound);
        }

        if (!string.Equals(order.ClientId, refund.RequesterId, StringComparison.Ordinal))
        {
            return RefundPlan.Refuse(PaymentRefundRefusal.NotClient);
        }

        if (!RefundEligibility.OrderStatusesFor(refund.Kind).Contains(order.Status))
        {
            return RefundPlan.Refuse(PaymentRefundRefusal.OrderNotRefundable);
        }

        // A clawback also needs an Open dispute record on the order that its client opened, not only the Disputed
        // status. It is read from the same records as the order and the payments.
        if (refund.Kind == PaymentRefundKind.Clawback
            && !RefundEligibility.HasClawbackDispute(order.Id, order.ClientId, disputes))
        {
            return RefundPlan.Refuse(PaymentRefundRefusal.OrderNotRefundable);
        }

        var paymentStatuses = RefundEligibility.PaymentStatusesFor(refund.Kind);
        var listed = new List<Payment>(refund.PaymentIds.Count);
        foreach (var paymentId in refund.PaymentIds)
        {
            if (!payments.TryGetValue(paymentId, out var payment)
                || !string.Equals(payment.OrderId, order.Id, StringComparison.Ordinal)
                || !paymentStatuses.Contains(payment.Status))
            {
                return RefundPlan.Refuse(PaymentRefundRefusal.PaymentNotRefundable);
            }

            listed.Add(payment);
        }

        if (!string.Equals(order.Currency, refund.Currency, StringComparison.Ordinal)
            || listed.Any(payment => !string.Equals(payment.Currency, refund.Currency, StringComparison.Ordinal)))
        {
            return RefundPlan.Refuse(PaymentRefundRefusal.CurrencyMismatch);
        }

        if (listed.Sum(payment => payment.RemainingAmount) < refund.Amount)
        {
            return RefundPlan.Refuse(PaymentRefundRefusal.AmountMismatch);
        }

        // Filled in the listed order: each payment takes the smaller of its remaining amount and what is still to refund.
        var changed = new List<Payment>(listed.Count);
        var toRefund = refund.Amount;
        foreach (var payment in listed)
        {
            var share = Math.Min(payment.RemainingAmount, toRefund);
            if (share <= 0)
            {
                continue;
            }

            toRefund -= share;
            var refundedAmount = payment.RefundedAmount + share;
            changed.Add(refundedAmount == payment.Amount
                ? payment with
                {
                    Status = PaymentStatus.Refunded,
                    HoldReason = null,
                    ExpectedReleaseAt = null,
                    ReleasedAt = null,
                    RefundedAmount = refundedAmount,
                }
                : payment with { RefundedAmount = refundedAmount });
        }

        // A full refund (every payment of the order now Refunded) cancels the order; a partial one leaves it as it is.
        var changedById = changed.ToDictionary(payment => payment.Id, StringComparer.Ordinal);
        var cancelsOrder = payments.Values
            .Where(payment => string.Equals(payment.OrderId, order.Id, StringComparison.Ordinal))
            .Select(payment => changedById.GetValueOrDefault(payment.Id, payment))
            .All(payment => payment.Status == PaymentStatus.Refunded);

        return RefundPlan.Accept(Array.AsReadOnly(changed.ToArray()), cancelsOrder);
    }

    // \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[A-Z]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPattern();
}

/// <summary>
/// The outcome of <see cref="RefundPlanner.Plan"/>: a <see cref="Refusal"/>, or the payments the refund changes (in the
/// listed order, each with its new refunded amount and status) and whether the order becomes
/// <see cref="OrderStatus.Cancelled"/>.
/// </summary>
internal sealed record RefundPlan(PaymentRefundRefusal? Refusal, IReadOnlyList<Payment> ChangedPayments, bool CancelsOrder)
{
    private static readonly IReadOnlyList<Payment> NoPayments = Array.AsReadOnly(Array.Empty<Payment>());

    public static RefundPlan Refuse(PaymentRefundRefusal reason) => new(reason, NoPayments, CancelsOrder: false);

    public static RefundPlan Accept(IReadOnlyList<Payment> changedPayments, bool cancelsOrder) =>
        new(Refusal: null, changedPayments, cancelsOrder);
}

/// <summary>The idempotency payload rule every <see cref="IMarketplaceRefundWriter"/> shares.</summary>
internal static class RefundIdempotency
{
    /// <summary>
    /// Whether two refunds with the same tenant and key carry the same payload: order, requester, payment ids (in order),
    /// amount, currency and kind. The fencing token is not part of it.
    /// </summary>
    public static bool SamePayload(PaymentRefund earlier, PaymentRefund refund) =>
        string.Equals(earlier.OrderId, refund.OrderId, StringComparison.Ordinal)
        && string.Equals(earlier.RequesterId, refund.RequesterId, StringComparison.Ordinal)
        && earlier.PaymentIds.SequenceEqual(refund.PaymentIds, StringComparer.Ordinal)
        && earlier.Amount == refund.Amount
        && string.Equals(earlier.Currency, refund.Currency, StringComparison.Ordinal)
        && earlier.Kind == refund.Kind;
}
