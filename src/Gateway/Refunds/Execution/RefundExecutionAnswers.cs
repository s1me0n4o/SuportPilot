using System.Globalization;
using SupportPilot.Marketplace;

namespace SupportPilot.Gateway.Refunds.Execution;

/// <summary>
/// Every ticket answer the refund executor writes. They are fixed texts: only an Executed refund and an order-specific
/// refusal name the stored order (and the amount); a request the backend could not match to an order, one whose
/// requester is not the order's client, and a dead-lettered one get a generic answer without any stored value.
/// </summary>
public static class RefundExecutionAnswers
{
    public const string GenericFailed = "Your refund could not be issued. A human support agent will follow up.";

    public const string DeadLettered = "We could not confirm your refund yet. A human support agent will check it and follow up.";

    public static string Executed(decimal amount, string currency, string orderId) => string.Create(
        CultureInfo.InvariantCulture, $"Your refund of {amount:0.00} {currency} for order {orderId} has been issued.");

    public static string Failed(string orderId) =>
        $"Your refund for order {orderId} could not be issued. A human support agent will follow up.";

    /// <summary>
    /// The answer for a refusal: <see cref="GenericFailed"/> when the stored order was not found, the requester is not
    /// its client or the request was invalid (the stored order id is not echoed back, and a non-owner does not learn that
    /// the order exists), <see cref="Failed"/> otherwise.
    /// </summary>
    public static string ForRefusal(PaymentRefundRefusal reason, string orderId) => reason
        is PaymentRefundRefusal.OrderNotFound or PaymentRefundRefusal.NotClient or PaymentRefundRefusal.InvalidRequest
        ? GenericFailed
        : Failed(orderId);
}
