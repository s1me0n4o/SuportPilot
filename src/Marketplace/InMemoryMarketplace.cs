using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace SupportPilot.Marketplace;

/// <summary>
/// The sample marketplace backend in memory, over a <see cref="MarketplaceData"/> seed. Every lookup and every refund
/// first selects the requested tenant, so only that tenant's records are ever read or changed. Users are frozen;
/// payments change only through refunds, fully or partly (<see cref="RefundPaymentsAsync"/>), orders change only through
/// a full refund (every payment of the order <see cref="PaymentStatus.Refunded"/> makes the order
/// <see cref="OrderStatus.Cancelled"/>), and
/// disputes keep their seed values unless a test replaces one (<see cref="ReplaceDispute"/>).
/// The state, the idempotency records included, lives in this instance only: it is not shared between processes and a
/// restart resets it to the seed, so it is an <see cref="IProcessLocalRefundWriter"/>. It implements the fencing contract
/// of <see cref="IMarketplaceRefundWriter"/> with a highest-seen token that also lives in this instance only, so it
/// fences only the lease re-takes of its own process.
/// </summary>
/// <remarks>
/// Payments, orders and disputes are one immutable snapshot per tenant, swapped under a lock together with the
/// idempotency record after a refund's checks pass. A refund checks the order, its dispute records and its payments in
/// the same snapshot. A read takes the current snapshot without the lock, so it sees every completed refund and never a
/// half-applied one.
/// </remarks>
public sealed partial class InMemoryMarketplace : IMarketplaceReader, IProcessLocalRefundWriter
{
    private static readonly IReadOnlyList<Payment> NoPayments = Array.AsReadOnly(Array.Empty<Payment>());

    private readonly MarketplaceData _data;
    private readonly Lock _refundLock = new();

    // Written only under _refundLock; read without it.
    private volatile LiveState _state;

    // The successful refunds by tenant and idempotency key. Guarded by _refundLock.
    private readonly Dictionary<(string TenantId, string IdempotencyKey), PaymentRefund> _refunds = new();

    // The highest fencing token seen, across all tenants. Guarded by _refundLock.
    private long? _highestFencingToken;

    public InMemoryMarketplace(MarketplaceData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        _data = data;
        _state = new LiveState(
            data.Tenants.ToImmutableDictionary(
                tenant => tenant.Key,
                tenant => tenant.Value.Payments.ToImmutableDictionary(StringComparer.Ordinal),
                StringComparer.Ordinal),
            data.Tenants.ToImmutableDictionary(
                tenant => tenant.Key,
                tenant => tenant.Value.Orders.ToImmutableDictionary(StringComparer.Ordinal),
                StringComparer.Ordinal),
            data.Tenants.ToImmutableDictionary(
                tenant => tenant.Key,
                tenant => tenant.Value.Disputes.ToImmutableDictionary(StringComparer.Ordinal),
                StringComparer.Ordinal));
    }

    public Task<MarketplaceUser?> GetUserAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        Validate(tenantId, userId, nameof(userId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<MarketplaceUser?>(cancellationToken);
        }

        return Task.FromResult(FindTenant(tenantId)?.Users.GetValueOrDefault(userId));
    }

    public Task<Order?> GetOrderAsync(string tenantId, string orderId, CancellationToken cancellationToken)
    {
        Validate(tenantId, orderId, nameof(orderId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<Order?>(cancellationToken);
        }

        return Task.FromResult(_state.Orders.GetValueOrDefault(tenantId)?.GetValueOrDefault(orderId));
    }

    public Task<Payment?> GetPaymentAsync(string tenantId, string paymentId, CancellationToken cancellationToken)
    {
        Validate(tenantId, paymentId, nameof(paymentId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<Payment?>(cancellationToken);
        }

        return Task.FromResult(_state.Payments.GetValueOrDefault(tenantId)?.GetValueOrDefault(paymentId));
    }

    public Task<IReadOnlyList<Payment>> GetOrderPaymentsAsync(string tenantId, string orderId, CancellationToken cancellationToken)
    {
        Validate(tenantId, orderId, nameof(orderId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<Payment>>(cancellationToken);
        }

        var state = _state;
        if (state.Orders.GetValueOrDefault(tenantId)?.ContainsKey(orderId) != true)
        {
            return Task.FromResult(NoPayments);
        }

        var payments = state.Payments[tenantId].Values
            .Where(payment => string.Equals(payment.OrderId, orderId, StringComparison.Ordinal))
            .OrderBy(payment => payment.CreatedAt)
            .ThenBy(payment => payment.Id, StringComparer.Ordinal)
            .ToArray();
        return Task.FromResult<IReadOnlyList<Payment>>(Array.AsReadOnly(payments));
    }

    public Task<UserHistory?> GetUserHistoryAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        Validate(tenantId, userId, nameof(userId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<UserHistory?>(cancellationToken);
        }

        var tenant = FindTenant(tenantId);
        if (tenant is null || !tenant.Users.TryGetValue(userId, out var user))
        {
            return Task.FromResult<UserHistory?>(null);
        }

        var state = _state;
        var orders = state.Orders[tenantId].Values
            .Where(order => string.Equals(order.ClientId, userId, StringComparison.Ordinal)
                || string.Equals(order.FreelancerId, userId, StringComparison.Ordinal))
            .OrderByDescending(order => order.CreatedAt)
            .ThenBy(order => order.Id, StringComparer.Ordinal)
            .ToArray();
        var orderIds = orders.Select(order => order.Id).ToHashSet(StringComparer.Ordinal);
        var disputes = state.Disputes[tenantId].Values
            .Where(dispute => orderIds.Contains(dispute.OrderId))
            .OrderByDescending(dispute => dispute.OpenedAt)
            .ThenBy(dispute => dispute.Id, StringComparer.Ordinal)
            .ToArray();

        return Task.FromResult<UserHistory?>(new UserHistory(user, Array.AsReadOnly(orders), Array.AsReadOnly(disputes)));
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

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<PaymentRefundResult>(cancellationToken);
        }

        lock (_refundLock)
        {
            return Task.FromResult(RefundLocked(refund));
        }
    }

    private PaymentRefundResult RefundLocked(PaymentRefund refund)
    {
        // The fencing check comes first: a fenced call never replays, never refunds and leaves the records unchanged.
        if (_highestFencingToken is { } highest && (refund.FencingToken is not { } token || token < highest))
        {
            return new PaymentRefundResult.Fenced();
        }

        if (refund.FencingToken is { } current)
        {
            // Raised even when the call is refused below.
            _highestFencingToken = Math.Max(_highestFencingToken ?? current, current);
        }

        if (!IsWellFormed(refund))
        {
            return Refused(PaymentRefundRefusal.InvalidRequest);
        }

        var key = (refund.TenantId, refund.IdempotencyKey);
        if (_refunds.TryGetValue(key, out var earlier))
        {
            return SamePayload(earlier, refund)
                ? new PaymentRefundResult.Refunded(earlier.PaymentIds, earlier.Amount, earlier.Currency, Replayed: true)
                : Refused(PaymentRefundRefusal.IdempotencyConflict);
        }

        var state = _state;
        var tenantOrders = state.Orders.GetValueOrDefault(refund.TenantId);
        if (tenantOrders is null || !tenantOrders.TryGetValue(refund.OrderId, out var order))
        {
            return Refused(PaymentRefundRefusal.OrderNotFound);
        }

        if (!string.Equals(order.ClientId, refund.RequesterId, StringComparison.Ordinal))
        {
            return Refused(PaymentRefundRefusal.NotClient);
        }

        if (!RefundEligibility.OrderStatusesFor(refund.Kind).Contains(order.Status))
        {
            return Refused(PaymentRefundRefusal.OrderNotRefundable);
        }

        // A clawback also needs an Open dispute record on the order that its client opened, not only the Disputed
        // status. It is read from the same snapshot as the order and the payments.
        if (refund.Kind == PaymentRefundKind.Clawback
            && !RefundEligibility.HasClawbackDispute(order.Id, order.ClientId, state.Disputes[refund.TenantId].Values))
        {
            return Refused(PaymentRefundRefusal.OrderNotRefundable);
        }

        var paymentStatuses = RefundEligibility.PaymentStatusesFor(refund.Kind);
        var tenantPayments = state.Payments[refund.TenantId];
        var payments = new List<Payment>(refund.PaymentIds.Count);
        foreach (var paymentId in refund.PaymentIds)
        {
            if (!tenantPayments.TryGetValue(paymentId, out var payment)
                || !string.Equals(payment.OrderId, order.Id, StringComparison.Ordinal)
                || !paymentStatuses.Contains(payment.Status))
            {
                return Refused(PaymentRefundRefusal.PaymentNotRefundable);
            }

            payments.Add(payment);
        }

        if (!string.Equals(order.Currency, refund.Currency, StringComparison.Ordinal)
            || payments.Any(payment => !string.Equals(payment.Currency, refund.Currency, StringComparison.Ordinal)))
        {
            return Refused(PaymentRefundRefusal.CurrencyMismatch);
        }

        if (payments.Sum(payment => payment.RemainingAmount) < refund.Amount)
        {
            return Refused(PaymentRefundRefusal.AmountMismatch);
        }

        // Filled in the listed order: each payment takes the smaller of its remaining amount and what is still to refund.
        var changed = new List<KeyValuePair<string, Payment>>(payments.Count);
        var toRefund = refund.Amount;
        foreach (var payment in payments)
        {
            var share = Math.Min(payment.RemainingAmount, toRefund);
            if (share <= 0)
            {
                continue;
            }

            toRefund -= share;
            var refundedAmount = payment.RefundedAmount + share;
            changed.Add(KeyValuePair.Create(
                payment.Id,
                refundedAmount == payment.Amount
                    ? payment with
                    {
                        Status = PaymentStatus.Refunded,
                        HoldReason = null,
                        ExpectedReleaseAt = null,
                        ReleasedAt = null,
                        RefundedAmount = refundedAmount,
                    }
                    : payment with { RefundedAmount = refundedAmount }));
        }

        var refunded = tenantPayments.SetItems(changed);
        // A full refund (every payment of the order now Refunded) cancels the order; a partial one leaves it as it is.
        var fullyRefunded = refunded.Values
            .Where(payment => string.Equals(payment.OrderId, order.Id, StringComparison.Ordinal))
            .All(payment => payment.Status == PaymentStatus.Refunded);
        var orders = fullyRefunded ? tenantOrders.SetItem(order.Id, order with { Status = OrderStatus.Cancelled }) : tenantOrders;

        // The idempotency record, the payments and the order change in one step under the lock.
        var remembered = refund with { PaymentIds = Array.AsReadOnly(refund.PaymentIds.ToArray()) };
        _refunds[key] = remembered;
        _state = state with
        {
            Payments = state.Payments.SetItem(refund.TenantId, refunded),
            Orders = state.Orders.SetItem(refund.TenantId, orders),
        };

        return new PaymentRefundResult.Refunded(remembered.PaymentIds, refund.Amount, refund.Currency, Replayed: false);
    }

    /// <summary>
    /// At least one payment id, none blank or repeated, a positive amount with at most two decimal places, a three-letter
    /// currency and a defined kind.
    /// </summary>
    private static bool IsWellFormed(PaymentRefund refund) =>
        Enum.IsDefined(refund.Kind)
        && refund.PaymentIds is { Count: > 0 } paymentIds
        && paymentIds.All(paymentId => !string.IsNullOrWhiteSpace(paymentId))
        && paymentIds.Distinct(StringComparer.Ordinal).Count() == paymentIds.Count
        && refund.Amount > 0
        && refund.Amount == decimal.Round(refund.Amount, 2)
        && refund.Currency is not null
        && CurrencyPattern().IsMatch(refund.Currency);

    private static bool SamePayload(PaymentRefund earlier, PaymentRefund refund) =>
        string.Equals(earlier.OrderId, refund.OrderId, StringComparison.Ordinal)
        && string.Equals(earlier.RequesterId, refund.RequesterId, StringComparison.Ordinal)
        && earlier.PaymentIds.SequenceEqual(refund.PaymentIds, StringComparer.Ordinal)
        && earlier.Amount == refund.Amount
        && string.Equals(earlier.Currency, refund.Currency, StringComparison.Ordinal)
        && earlier.Kind == refund.Kind;

    private static PaymentRefundResult Refused(PaymentRefundRefusal reason) => new PaymentRefundResult.Refused(reason);

    /// <summary>
    /// Replaces the dispute with the same tenant and id as <paramref name="dispute"/>, under the refund lock. The sample
    /// backend has no dispute workflow; this lets tests change a dispute (for example resolve it) in the live state.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The tenant has no dispute with that id.</exception>
    internal void ReplaceDispute(Dispute dispute)
    {
        ArgumentNullException.ThrowIfNull(dispute);
        lock (_refundLock)
        {
            var state = _state;
            var disputes = state.Disputes.GetValueOrDefault(dispute.TenantId);
            if (disputes is null || !disputes.ContainsKey(dispute.Id))
            {
                throw new KeyNotFoundException($"Tenant '{dispute.TenantId}' has no dispute '{dispute.Id}'.");
            }

            _state = state with { Disputes = state.Disputes.SetItem(dispute.TenantId, disputes.SetItem(dispute.Id, dispute)) };
        }
    }

    private MarketplaceTenant? FindTenant(string tenantId) => _data.Tenants.GetValueOrDefault(tenantId);

    /// <summary>The records that change, per tenant and id; replaced as a whole so a read never sees half a refund.</summary>
    private sealed record LiveState(
        ImmutableDictionary<string, ImmutableDictionary<string, Payment>> Payments,
        ImmutableDictionary<string, ImmutableDictionary<string, Order>> Orders,
        ImmutableDictionary<string, ImmutableDictionary<string, Dispute>> Disputes);

    // \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[A-Z]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPattern();

    private static void Validate(string tenantId, string id, string idParameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(id, idParameterName);
    }
}
