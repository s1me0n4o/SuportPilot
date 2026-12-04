using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace SupportPilot.Marketplace;

/// <summary>
/// The sample marketplace backend in memory, over a <see cref="MarketplaceData"/> seed. Every lookup and every refund
/// first selects the requested tenant, so only that tenant's records are ever read or changed. Users, orders and
/// disputes are frozen; payments change only through <see cref="RefundPaymentsAsync"/>. The state lives in this
/// instance only: it is not shared between processes and a restart resets it to the seed.
/// </summary>
/// <remarks>
/// Payments are an immutable snapshot per tenant, swapped under a lock after a refund's checks pass. A read takes the
/// current snapshot without the lock, so it sees every completed refund and never a half-applied one.
/// </remarks>
public sealed partial class InMemoryMarketplace : IMarketplaceReader, IMarketplaceRefundWriter
{
    private static readonly IReadOnlyList<Payment> NoPayments = Array.AsReadOnly(Array.Empty<Payment>());

    private readonly MarketplaceData _data;
    private readonly Lock _refundLock = new();

    // Written only under _refundLock; read without it.
    private volatile ImmutableDictionary<string, ImmutableDictionary<string, Payment>> _payments;

    // The successful refunds by tenant and idempotency key. Guarded by _refundLock.
    private readonly Dictionary<(string TenantId, string IdempotencyKey), PaymentRefund> _refunds = new();

    public InMemoryMarketplace(MarketplaceData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        _data = data;
        _payments = data.Tenants.ToImmutableDictionary(
            tenant => tenant.Key,
            tenant => tenant.Value.Payments.ToImmutableDictionary(StringComparer.Ordinal),
            StringComparer.Ordinal);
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

        return Task.FromResult(FindTenant(tenantId)?.Orders.GetValueOrDefault(orderId));
    }

    public Task<Payment?> GetPaymentAsync(string tenantId, string paymentId, CancellationToken cancellationToken)
    {
        Validate(tenantId, paymentId, nameof(paymentId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<Payment?>(cancellationToken);
        }

        return Task.FromResult(FindPayments(tenantId)?.GetValueOrDefault(paymentId));
    }

    public Task<IReadOnlyList<Payment>> GetOrderPaymentsAsync(string tenantId, string orderId, CancellationToken cancellationToken)
    {
        Validate(tenantId, orderId, nameof(orderId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<Payment>>(cancellationToken);
        }

        var tenant = FindTenant(tenantId);
        if (tenant is null || !tenant.Orders.ContainsKey(orderId))
        {
            return Task.FromResult(NoPayments);
        }

        var payments = FindPayments(tenantId)!.Values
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

        var orders = tenant.Orders.Values
            .Where(order => string.Equals(order.ClientId, userId, StringComparison.Ordinal)
                || string.Equals(order.FreelancerId, userId, StringComparison.Ordinal))
            .OrderByDescending(order => order.CreatedAt)
            .ThenBy(order => order.Id, StringComparer.Ordinal)
            .ToArray();
        var orderIds = orders.Select(order => order.Id).ToHashSet(StringComparer.Ordinal);
        var disputes = tenant.Disputes.Values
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
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<PaymentRefundResult>(cancellationToken);
        }

        if (!IsWellFormed(refund))
        {
            return Task.FromResult(Refused(PaymentRefundRefusal.InvalidRequest));
        }

        lock (_refundLock)
        {
            return Task.FromResult(RefundLocked(refund));
        }
    }

    private PaymentRefundResult RefundLocked(PaymentRefund refund)
    {
        var key = (refund.TenantId, refund.IdempotencyKey);
        if (_refunds.TryGetValue(key, out var earlier))
        {
            return SamePayload(earlier, refund)
                ? new PaymentRefundResult.Refunded(earlier.PaymentIds, earlier.Amount, earlier.Currency, Replayed: true)
                : Refused(PaymentRefundRefusal.IdempotencyConflict);
        }

        var tenant = FindTenant(refund.TenantId);
        if (tenant is null || !tenant.Orders.TryGetValue(refund.OrderId, out var order))
        {
            return Refused(PaymentRefundRefusal.OrderNotFound);
        }

        if (!string.Equals(order.ClientId, refund.RequesterId, StringComparison.Ordinal))
        {
            return Refused(PaymentRefundRefusal.NotClient);
        }

        if (!RefundEligibility.OrderStatuses.Contains(order.Status))
        {
            return Refused(PaymentRefundRefusal.OrderNotRefundable);
        }

        var tenantPayments = _payments[refund.TenantId];
        var payments = new List<Payment>(refund.PaymentIds.Count);
        foreach (var paymentId in refund.PaymentIds)
        {
            if (!tenantPayments.TryGetValue(paymentId, out var payment)
                || !string.Equals(payment.OrderId, order.Id, StringComparison.Ordinal)
                || !RefundEligibility.PaymentStatuses.Contains(payment.Status))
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

        if (payments.Sum(payment => payment.Amount) != refund.Amount)
        {
            return Refused(PaymentRefundRefusal.AmountMismatch);
        }

        var refunded = tenantPayments.SetItems(payments.Select(payment => KeyValuePair.Create(
            payment.Id,
            payment with { Status = PaymentStatus.Refunded, HoldReason = null, ExpectedReleaseAt = null, ReleasedAt = null })));
        var remembered = refund with { PaymentIds = Array.AsReadOnly(refund.PaymentIds.ToArray()) };
        _refunds[key] = remembered;
        _payments = _payments.SetItem(refund.TenantId, refunded);

        return new PaymentRefundResult.Refunded(remembered.PaymentIds, refund.Amount, refund.Currency, Replayed: false);
    }

    /// <summary>At least one payment id, none blank or repeated, a positive amount and a three-letter currency.</summary>
    private static bool IsWellFormed(PaymentRefund refund) =>
        refund.PaymentIds is { Count: > 0 } paymentIds
        && paymentIds.All(paymentId => !string.IsNullOrWhiteSpace(paymentId))
        && paymentIds.Distinct(StringComparer.Ordinal).Count() == paymentIds.Count
        && refund.Amount > 0
        && refund.Currency is not null
        && CurrencyPattern().IsMatch(refund.Currency);

    private static bool SamePayload(PaymentRefund earlier, PaymentRefund refund) =>
        string.Equals(earlier.OrderId, refund.OrderId, StringComparison.Ordinal)
        && string.Equals(earlier.RequesterId, refund.RequesterId, StringComparison.Ordinal)
        && earlier.PaymentIds.SequenceEqual(refund.PaymentIds, StringComparer.Ordinal)
        && earlier.Amount == refund.Amount
        && string.Equals(earlier.Currency, refund.Currency, StringComparison.Ordinal);

    private static PaymentRefundResult Refused(PaymentRefundRefusal reason) => new PaymentRefundResult.Refused(reason);

    private MarketplaceTenant? FindTenant(string tenantId) => _data.Tenants.GetValueOrDefault(tenantId);

    private ImmutableDictionary<string, Payment>? FindPayments(string tenantId) => _payments.GetValueOrDefault(tenantId);

    // \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[A-Z]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPattern();

    private static void Validate(string tenantId, string id, string idParameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(id, idParameterName);
    }
}
