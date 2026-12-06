using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using SupportPilot.Marketplace;

namespace SupportPilot.McpServer.Tests.Tools;

/// <summary>
/// An <see cref="IMarketplaceReader"/> that records every call, delegates to an inner reader (the embedded seed
/// by default), can throw a given exception and honours cancellation.
/// </summary>
internal sealed class FakeMarketplaceReader : IMarketplaceReader
{
    private readonly IMarketplaceReader _inner;

    public FakeMarketplaceReader(IMarketplaceReader? inner = null)
    {
        _inner = inner ?? new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
    }

    public ConcurrentQueue<string> Calls { get; } = new();

    public Exception? ThrowOnCall { get; set; }

    /// <summary>When set, <see cref="ThrowOnCall"/> is thrown only by the reader method of this name.</summary>
    public string? ThrowOnlyOn { get; set; }

    public Task<MarketplaceUser?> GetUserAsync(string tenantId, string userId, CancellationToken cancellationToken) =>
        Run(nameof(GetUserAsync), cancellationToken, () => _inner.GetUserAsync(tenantId, userId, cancellationToken));

    public Task<Order?> GetOrderAsync(string tenantId, string orderId, CancellationToken cancellationToken) =>
        Run(nameof(GetOrderAsync), cancellationToken, () => _inner.GetOrderAsync(tenantId, orderId, cancellationToken));

    public Task<Payment?> GetPaymentAsync(string tenantId, string paymentId, CancellationToken cancellationToken) =>
        Run(nameof(GetPaymentAsync), cancellationToken, () => _inner.GetPaymentAsync(tenantId, paymentId, cancellationToken));

    public Task<IReadOnlyList<Payment>> GetOrderPaymentsAsync(string tenantId, string orderId, CancellationToken cancellationToken) =>
        Run(nameof(GetOrderPaymentsAsync), cancellationToken, () => _inner.GetOrderPaymentsAsync(tenantId, orderId, cancellationToken));

    public Task<UserHistory?> GetUserHistoryAsync(string tenantId, string userId, CancellationToken cancellationToken) =>
        Run(nameof(GetUserHistoryAsync), cancellationToken, () => _inner.GetUserHistoryAsync(tenantId, userId, cancellationToken));

    private async Task<T> Run<T>(string method, CancellationToken cancellationToken, Func<Task<T>> call)
    {
        Calls.Enqueue(method);
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        if (ThrowOnCall is not null && (ThrowOnlyOn is null || ThrowOnlyOn == method))
        {
            throw ThrowOnCall;
        }

        return await call();
    }
}

/// <summary>Collects every log entry with its level and formatted message.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }
}

internal static class ToolResultText
{
    /// <summary>The text of a result that must have exactly one text block.</summary>
    public static string Of(CallToolResult result)
    {
        var block = Assert.Single(result.Content);
        return Assert.IsType<TextContentBlock>(block).Text;
    }
}

/// <summary>
/// An <see cref="IMarketplaceReader"/> over one tenant's hand-built orders, payments and disputes, for cases the seed
/// does not have. Payments are returned oldest first, like the real reader. A user's history holds their orders (as
/// client or freelancer) and the disputes on those orders; a user with no order has no history.
/// </summary>
internal sealed class StubMarketplaceReader(
    string ownTenantId,
    IReadOnlyList<Order> orders,
    IReadOnlyList<Payment> payments,
    IReadOnlyList<Dispute>? disputes = null) : IMarketplaceReader
{
    private readonly IReadOnlyList<Dispute> _disputes = disputes ?? [];

    public Task<MarketplaceUser?> GetUserAsync(string tenantId, string userId, CancellationToken cancellationToken) =>
        Task.FromResult<MarketplaceUser?>(null);

    public Task<Order?> GetOrderAsync(string tenantId, string orderId, CancellationToken cancellationToken) =>
        Task.FromResult(tenantId == ownTenantId ? orders.FirstOrDefault(order => order.Id == orderId) : null);

    public Task<Payment?> GetPaymentAsync(string tenantId, string paymentId, CancellationToken cancellationToken) =>
        Task.FromResult(tenantId == ownTenantId ? payments.FirstOrDefault(payment => payment.Id == paymentId) : null);

    public Task<IReadOnlyList<Payment>> GetOrderPaymentsAsync(string tenantId, string orderId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Payment>>(tenantId == ownTenantId
            ? payments.Where(payment => payment.OrderId == orderId).OrderBy(payment => payment.CreatedAt).ToArray()
            : []);

    public Task<UserHistory?> GetUserHistoryAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        var own = tenantId == ownTenantId
            ? orders.Where(order => order.ClientId == userId || order.FreelancerId == userId).ToArray()
            : [];
        if (own.Length == 0)
        {
            return Task.FromResult<UserHistory?>(null);
        }

        var orderIds = own.Select(order => order.Id).ToHashSet();
        var user = new MarketplaceUser(userId, tenantId, "Stub user", UserRole.Client, "IE", DateTimeOffset.UnixEpoch);
        return Task.FromResult<UserHistory?>(
            new UserHistory(user, own, _disputes.Where(dispute => orderIds.Contains(dispute.OrderId)).ToArray()));
    }
}

/// <summary>
/// An in-memory <see cref="IRefundLedgerReader"/> keyed by tenant and payment id, that can throw a given exception or
/// wait until its call is cancelled. Empty by default, so a <see cref="LedgerMarketplace"/> over it reads like the seed.
/// </summary>
internal sealed class FakeRefundLedger : IRefundLedgerReader
{
    private readonly ConcurrentDictionary<(string TenantId, string PaymentId), decimal> _rows = new();

    public ConcurrentQueue<string> Tenants { get; } = new();

    public Exception? ThrowOnCall { get; set; }

    public bool WaitUntilCancelled { get; set; }

    public FakeRefundLedger Set(string tenantId, string paymentId, decimal amount)
    {
        _rows[(tenantId, paymentId)] = amount;
        return this;
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetRefundedAmountsAsync(
        string tenantId, IReadOnlyCollection<string> paymentIds, CancellationToken cancellationToken)
    {
        Tenants.Enqueue(tenantId);
        if (WaitUntilCancelled)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (ThrowOnCall is not null)
        {
            throw ThrowOnCall;
        }

        return paymentIds
            .Where(paymentId => _rows.ContainsKey((tenantId, paymentId)))
            .ToDictionary(paymentId => paymentId, paymentId => _rows[(tenantId, paymentId)], StringComparer.Ordinal);
    }

    /// <summary>The seed marketplace read through this ledger, as the McpServer reads it.</summary>
    public LedgerMarketplace Marketplace() => new(MarketplaceSeed.LoadEmbedded(), this);
}

/// <summary>Collects every formatted log line of a host, with its exception text when there is one.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public string AllText => string.Join(Environment.NewLine, Lines);

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            provider.Lines.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
        }
    }
}
