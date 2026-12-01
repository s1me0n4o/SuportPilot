using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SupportPilot.Marketplace;
using SupportPilot.McpServer.Context;

namespace SupportPilot.McpServer.Tools;

/// <summary>
/// The read tools over the marketplace backend. The tenant and the requester come only from the injected
/// <see cref="TicketContext"/>; the model can pass nothing but record ids. A record is returned only when the
/// requester is a party to it, and an unknown id, another tenant's id and a record the requester is not a party to
/// all give the same "not found" result.
/// </summary>
[McpServerToolType]
public sealed partial class MarketplaceReadTools
{
    public const string GetOrderName = "get_order";
    public const string GetPaymentName = "get_payment";
    public const string GetUserHistoryName = "get_user_history";

    public const int MaxIdLength = 100;

    public const string InvalidOrderIdMessage = "The orderId is not valid.";
    public const string InvalidPaymentIdMessage = "The paymentId is not valid.";
    public const string OrderNotFoundMessage = "Order not found.";
    public const string PaymentNotFoundMessage = "Payment not found.";
    public const string UserNotFoundMessage = "No marketplace account was found for this requester.";
    public const string BackendErrorMessage = "The marketplace backend is unavailable. Try again later or escalate.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IMarketplaceReader _reader;
    private readonly TicketContext _context;
    private readonly ILogger<MarketplaceReadTools> _logger;

    public MarketplaceReadTools(IMarketplaceReader reader, TicketContext context, ILogger<MarketplaceReadTools> logger)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(logger);
        _reader = reader;
        _context = context;
        _logger = logger;
    }

    [McpServerTool(Name = GetOrderName, ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    [Description(
        "Returns one of the customer's own orders: its title, status, created, due and delivered dates, amount and " +
        "currency, the client and freelancer user ids, and the ids and statuses of its payments. " +
        "Returns 'Order not found.' when the order does not exist or the customer is not its client or freelancer.")]
    public Task<CallToolResult> GetOrderAsync(
        [Description("The order id, for example ord-1001.")] string orderId,
        CancellationToken cancellationToken) =>
        RunAsync(GetOrderName, orderId, InvalidOrderIdMessage, async () =>
        {
            var order = await _reader.GetOrderAsync(_context.TenantId, orderId, cancellationToken);
            if (order is null || !IsParty(order))
            {
                return null;
            }

            var payments = await _reader.GetOrderPaymentsAsync(_context.TenantId, order.Id, cancellationToken);
            return OrderView.From(order, payments);
        }, OrderNotFoundMessage, cancellationToken);

    [McpServerTool(Name = GetPaymentName, ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    [Description(
        "Returns one of the customer's own payments: its order id, amount, currency, status and dates. When the " +
        "payment is on hold, it also returns the hold reason and the expected release date. " +
        "Returns 'Payment not found.' when the payment does not exist or the customer is not a party to its order.")]
    public Task<CallToolResult> GetPaymentAsync(
        [Description("The payment id, for example pay-1001.")] string paymentId,
        CancellationToken cancellationToken) =>
        RunAsync(GetPaymentName, paymentId, InvalidPaymentIdMessage, async () =>
        {
            var payment = await _reader.GetPaymentAsync(_context.TenantId, paymentId, cancellationToken);
            if (payment is null)
            {
                return null;
            }

            var order = await _reader.GetOrderAsync(_context.TenantId, payment.OrderId, cancellationToken);
            return order is not null && IsParty(order) ? PaymentView.From(payment) : null;
        }, PaymentNotFoundMessage, cancellationToken);

    [McpServerTool(Name = GetUserHistoryName, ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    [Description(
        "Returns the customer's own marketplace profile, all of their orders (as client or freelancer, newest " +
        "first) and the disputes on those orders. Takes no arguments: it always returns the customer who opened " +
        "the ticket.")]
    public Task<CallToolResult> GetUserHistoryAsync(CancellationToken cancellationToken) =>
        RunAsync<UserHistoryView>(GetUserHistoryName, id: null, invalidMessage: null, async () =>
        {
            var history = await _reader.GetUserHistoryAsync(_context.TenantId, _context.RequesterId, cancellationToken);
            return history is null ? null : UserHistoryView.From(history);
        }, UserNotFoundMessage, cancellationToken);

    /// <summary>
    /// Validates the id (when the tool takes one), runs the lookup and turns its outcome into a result. The
    /// lookup returns null for every "not found" case. Error texts are fixed and never contain the id or an
    /// exception message.
    /// </summary>
    private async Task<CallToolResult> RunAsync<TView>(
        string tool,
        string? id,
        string? invalidMessage,
        Func<Task<TView?>> lookup,
        string notFoundMessage,
        CancellationToken cancellationToken)
        where TView : class
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (invalidMessage is not null && !IsValidId(id))
        {
            LogOutcome(_logger, tool, "invalid_argument", _context.TenantId);
            return Error(invalidMessage);
        }

        TView? view;
        try
        {
            view = await lookup();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogBackendError(_logger, tool, exception.GetType().FullName, _context.TenantId);
            return Error(BackendErrorMessage);
        }

        if (view is null)
        {
            LogOutcome(_logger, tool, "not_found", _context.TenantId);
            return Error(notFoundMessage);
        }

        LogOutcome(_logger, tool, "found", _context.TenantId);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(view, JsonOptions) }],
        };
    }

    private bool IsParty(Order order) =>
        string.Equals(order.ClientId, _context.RequesterId, StringComparison.Ordinal)
        || string.Equals(order.FreelancerId, _context.RequesterId, StringComparison.Ordinal);

    private static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= MaxIdLength && IdPattern().IsMatch(id);

    private static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };

    // \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[A-Za-z0-9._:-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "Tool {Tool} for tenant {TenantId}: {Outcome}")]
    private static partial void LogOutcome(ILogger logger, string tool, string outcome, string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool {Tool} for tenant {TenantId}: backend_error ({ErrorType})")]
    private static partial void LogBackendError(ILogger logger, string tool, string? errorType, string tenantId);
}
