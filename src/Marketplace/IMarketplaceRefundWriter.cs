namespace SupportPilot.Marketplace;

/// <summary>
/// Tenant-scoped refunds on the marketplace backend. The eligibility of every payment is re-checked against the live
/// records in the same atomic step that refunds them, so stale input can never refund a payment twice.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A null refund, or a blank <c>TenantId</c>, <c>IdempotencyKey</c>, <c>OrderId</c> or <c>RequesterId</c>, throws
/// <see cref="ArgumentException"/>.</item>
/// <item>An already-cancelled token throws <see cref="OperationCanceledException"/> and nothing changes.</item>
/// <item>A successful refund is remembered per tenant and idempotency key: the same key with the same payload replays it
/// (<see cref="PaymentRefundResult.Refunded.Replayed"/>), the same key with another payload is refused with
/// <see cref="PaymentRefundRefusal.IdempotencyConflict"/>. Refusals are not remembered.</item>
/// <item>A refusal changes nothing.</item>
/// </list>
/// Idempotency contract: an implementation must store the idempotency record durably, in the same atomic step as the
/// payment change (and the order status change), so a crash can never leave a refund without its record or a record
/// without its refund. Every caller that can use the same key must share that store. An implementation whose state lives
/// only in its process must implement <see cref="IProcessLocalRefundWriter"/> and be registered as one as well, so a host
/// can refuse to run it in more than one process (the host checks that registration, which a decorator around the
/// writer does not hide).
/// </remarks>
public interface IMarketplaceRefundWriter
{
    Task<PaymentRefundResult> RefundPaymentsAsync(PaymentRefund refund, CancellationToken cancellationToken);
}

/// <summary>
/// Marks an <see cref="IMarketplaceRefundWriter"/> whose payments and idempotency records live only in its process:
/// two processes would each refund once with the same key. Only one process may execute refunds through it.
/// </summary>
public interface IProcessLocalRefundWriter : IMarketplaceRefundWriter
{
}

/// <summary>A full refund of the listed payments of one order, asked for by the order's client.</summary>
public sealed record PaymentRefund(
    string TenantId,
    string IdempotencyKey,
    string OrderId,
    string RequesterId,
    IReadOnlyList<string> PaymentIds,
    decimal Amount,
    string Currency);

/// <summary>The outcome of <see cref="IMarketplaceRefundWriter.RefundPaymentsAsync"/>.</summary>
public abstract record PaymentRefundResult
{
    private PaymentRefundResult()
    {
    }

    /// <summary>
    /// Every listed payment is now <see cref="PaymentStatus.Refunded"/>. <see cref="Replayed"/> is true when this is
    /// the remembered result of an earlier call with the same key and payload, and nothing changed now.
    /// </summary>
    public sealed record Refunded(IReadOnlyList<string> PaymentIds, decimal Amount, string Currency, bool Replayed) : PaymentRefundResult;

    /// <summary>The refund was not made and nothing changed.</summary>
    public sealed record Refused(PaymentRefundRefusal Reason) : PaymentRefundResult;
}

public enum PaymentRefundRefusal
{
    /// <summary>Empty or duplicate payment ids, a blank payment id, an amount of zero or less, or a malformed currency.</summary>
    InvalidRequest,

    /// <summary>No such order in this tenant (an unknown tenant and another tenant's order included).</summary>
    OrderNotFound,

    /// <summary>The requester is not the order's client.</summary>
    NotClient,

    /// <summary>The order's status is not in <see cref="RefundEligibility.OrderStatuses"/>.</summary>
    OrderNotRefundable,

    /// <summary>A payment is not of this order, or is not in <see cref="RefundEligibility.PaymentStatuses"/>.</summary>
    PaymentNotRefundable,

    /// <summary>The payments' current amounts do not add up to the amount exactly.</summary>
    AmountMismatch,

    /// <summary>A payment's currency or the order's currency differs from the currency.</summary>
    CurrencyMismatch,

    /// <summary>The idempotency key was already used for a different refund.</summary>
    IdempotencyConflict,
}
