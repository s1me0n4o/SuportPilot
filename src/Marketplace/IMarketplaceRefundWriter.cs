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
/// <item>The <see cref="PaymentRefund.Kind"/> decides which orders and payments qualify
/// (<see cref="RefundEligibility.OrderStatusesFor"/>, <see cref="RefundEligibility.PaymentStatusesFor"/>): a
/// <see cref="PaymentRefundKind.HeldFunds"/> refund never touches a released payment, and a
/// <see cref="PaymentRefundKind.Clawback"/> touches only released payments of a disputed order that has an Open
/// dispute record opened by its client (<see cref="RefundEligibility.HasClawbackDispute"/>). An undefined kind is
/// refused with <see cref="PaymentRefundRefusal.InvalidRequest"/>. The kind is part of the idempotency payload.</item>
/// <item>A <see cref="PaymentRefund.FencingToken"/> of zero or less throws <see cref="ArgumentOutOfRangeException"/> and
/// nothing changes.</item>
/// </list>
/// Idempotency contract: an implementation must store the idempotency record durably, in the same atomic step as the
/// payment change (and the order status change), so a crash can never leave a refund without its record or a record
/// without its refund. Every caller that can use the same key must share that store. An implementation whose state lives
/// only in its process must implement <see cref="IProcessLocalRefundWriter"/> and be registered as one as well, so a host
/// can refuse to run it in more than one process (the host checks that registration, which a decorator around the
/// writer does not hide).
/// <para>
/// Fencing contract: the refund executor sends the fencing token of its executor lease
/// (<see cref="PaymentRefund.FencingToken"/>), and a token is strictly greater than any token an earlier lease holder got.
/// The backend keeps one highest-seen token for the whole backend, across all tenants, because the lease is
/// database-wide. In the same atomic step as the refund, it checks that token and raises it: a call whose token is lower
/// than the highest seen, or a call with no token once a token was seen, gets <see cref="PaymentRefundResult.Fenced"/>
/// and changes nothing (no refund, no replay, no idempotency record). A token equal to the highest is accepted, because
/// one holder makes many calls, and a call that passes the check raises the highest token even when it is then refused.
/// The highest token must be stored as durably as the idempotency records. So an executor that lost the lease after its
/// last check cannot still move money once a newer holder has called.
/// </para>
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

/// <summary>
/// A refund of up to the listed payments' remaining amounts (<see cref="Payment.RemainingAmount"/>), filled in the
/// listed order, of one order, asked for by the order's client. Each payment takes the smaller of its remaining amount
/// and what is still to refund; a payment whose refunded amount reaches its amount becomes
/// <see cref="PaymentStatus.Refunded"/>, a partly refunded one keeps its status with a higher
/// <see cref="Payment.RefundedAmount"/>, and one that takes nothing is unchanged. <see cref="FencingToken"/> is the
/// caller's executor lease token (null when it holds none); it is not part of the idempotency payload.
/// <see cref="Kind"/> says whether the payments are held funds or a clawback of released payments; it defaults to the
/// safe <see cref="PaymentRefundKind.HeldFunds"/>, so a caller can never claw back by accident, and it is part of the
/// idempotency payload.
/// </summary>
public sealed record PaymentRefund(
    string TenantId,
    string IdempotencyKey,
    string OrderId,
    string RequesterId,
    IReadOnlyList<string> PaymentIds,
    decimal Amount,
    string Currency,
    long? FencingToken = null,
    PaymentRefundKind Kind = PaymentRefundKind.HeldFunds);

/// <summary>What a <see cref="PaymentRefund"/> takes back.</summary>
public enum PaymentRefundKind
{
    /// <summary>Payments the platform still holds (<see cref="RefundEligibility.PaymentStatuses"/>).</summary>
    HeldFunds,

    /// <summary>
    /// Payments already released to the freelancer, taken back while a dispute on the order is open
    /// (<see cref="RefundEligibility.ClawbackOrderStatuses"/>, <see cref="RefundEligibility.ClawbackPaymentStatuses"/>,
    /// <see cref="RefundEligibility.HasClawbackDispute"/>).
    /// </summary>
    Clawback,
}

/// <summary>The outcome of <see cref="IMarketplaceRefundWriter.RefundPaymentsAsync"/>.</summary>
public abstract record PaymentRefundResult
{
    private PaymentRefundResult()
    {
    }

    /// <summary>
    /// <see cref="Amount"/> was refunded from the listed payments, filled in the listed order (a payment refunded in full
    /// is now <see cref="PaymentStatus.Refunded"/>). <see cref="Replayed"/> is true when this is
    /// the remembered result of an earlier call with the same key and payload, and nothing changed now.
    /// </summary>
    public sealed record Refunded(IReadOnlyList<string> PaymentIds, decimal Amount, string Currency, bool Replayed) : PaymentRefundResult;

    /// <summary>The refund was not made and nothing changed.</summary>
    public sealed record Refused(PaymentRefundRefusal Reason) : PaymentRefundResult;

    /// <summary>
    /// The call carried a fencing token older than one the backend has already seen (or none after one was seen).
    /// Nothing changed. Not a verdict on the refund: deliberately not a <see cref="PaymentRefundRefusal"/>.
    /// </summary>
    public sealed record Fenced : PaymentRefundResult;
}

public enum PaymentRefundRefusal
{
    /// <summary>
    /// Empty or duplicate payment ids, a blank payment id, an amount of zero or less or with more than two decimal places,
    /// a malformed currency or an undefined kind.
    /// </summary>
    InvalidRequest,

    /// <summary>No such order in this tenant (an unknown tenant and another tenant's order included).</summary>
    OrderNotFound,

    /// <summary>The requester is not the order's client.</summary>
    NotClient,

    /// <summary>
    /// The order's status is not in <see cref="RefundEligibility.OrderStatusesFor"/> the refund's kind (for a clawback:
    /// the order is no longer disputed), or a clawback's order has no Open dispute record opened by its client
    /// (<see cref="RefundEligibility.HasClawbackDispute"/>).
    /// </summary>
    OrderNotRefundable,

    /// <summary>
    /// A payment is not of this order, or is not in <see cref="RefundEligibility.PaymentStatusesFor"/> the refund's kind
    /// (a held-funds refund of a released payment, or a clawback of a pending or on-hold payment).
    /// </summary>
    PaymentNotRefundable,

    /// <summary>The amount is more than the listed payments' remaining amounts.</summary>
    AmountMismatch,

    /// <summary>A payment's currency or the order's currency differs from the currency.</summary>
    CurrencyMismatch,

    /// <summary>The idempotency key was already used for a different refund.</summary>
    IdempotencyConflict,
}
