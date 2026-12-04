using SupportPilot.Marketplace;

namespace SupportPilot.Gateway.Refunds.Execution;

/// <summary>
/// The <c>failure_reason</c> of a Failed request: the backend's <see cref="PaymentRefundRefusal"/> in snake_case. The
/// <c>refund_requests_failure_check</c> constraint of migration 0006 accepts exactly these codes.
/// </summary>
public static class RefundFailureCodes
{
    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(
        Enum.GetValues<PaymentRefundRefusal>().Select(For).ToArray());

    /// <summary>The code of <paramref name="refusal"/>. An undefined value throws <see cref="ArgumentOutOfRangeException"/>.</summary>
    public static string For(PaymentRefundRefusal refusal) => refusal switch
    {
        PaymentRefundRefusal.InvalidRequest => "invalid_request",
        PaymentRefundRefusal.OrderNotFound => "order_not_found",
        PaymentRefundRefusal.NotClient => "not_client",
        PaymentRefundRefusal.OrderNotRefundable => "order_not_refundable",
        PaymentRefundRefusal.PaymentNotRefundable => "payment_not_refundable",
        PaymentRefundRefusal.AmountMismatch => "amount_mismatch",
        PaymentRefundRefusal.CurrencyMismatch => "currency_mismatch",
        PaymentRefundRefusal.IdempotencyConflict => "idempotency_conflict",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, "Unknown refund refusal."),
    };
}
