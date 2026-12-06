using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SupportPilot.Marketplace;
using SupportPilot.McpServer.Context;

namespace SupportPilot.McpServer.Tools;

/// <summary>
/// The write tools over the marketplace backend. They never move money or change a record: <c>issue_refund</c>
/// checks that the requester may ask for a refund on the order and returns a proposal for a human to approve. The
/// tenant and the requester come only from the injected <see cref="TicketContext"/>; the model passes the order id
/// and a reason, never an amount, a payment id, a tenant or a requester. The kind of the proposal (<c>refund</c> of held
/// funds, or <c>clawback</c> of payments already released to the freelancer) is decided here from the live records,
/// never by the model: held funds are preferred, and a clawback is proposed only for a disputed order with an Open
/// dispute record that has no held payment but has released ones. Only payments with something left to refund
/// (<see cref="Payment.RemainingAmount"/> above zero) count, and the proposed amount is what is still refundable on
/// them, so a partly refunded payment is proposed for its remainder.
/// </summary>
[McpServerToolType]
public sealed partial class MarketplaceWriteTools
{
    public const string IssueRefundName = "issue_refund";

    public const int MaxReasonLength = 500;

    public const string InvalidOrderIdMessage = MarketplaceReadTools.InvalidOrderIdMessage;
    public const string InvalidReasonMessage = "The reason is not valid. Give a short reason of at most 500 characters.";
    public const string OrderNotFoundMessage = MarketplaceReadTools.OrderNotFoundMessage;
    public const string NotClientMessage = "Only the client of this order can request a refund.";
    public const string NotRefundableMessage =
        "This order has no payment that can be refunded through support. A human will review the request.";
    public const string BackendErrorMessage = MarketplaceReadTools.BackendErrorMessage;

    public const string PendingApprovalStatus = "PendingApproval";
    public const string ProposalMessage = "No money has moved. A human must approve this refund before it is issued.";
    public const string ClawbackProposalMessage =
        "No money has moved. This payment was already released to the freelancer, so two human approvers must approve " +
        "taking it back before any refund is issued.";

    public const string RefundKind = "refund";
    public const string ClawbackKind = "clawback";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IMarketplaceReader _reader;
    private readonly TicketContext _context;
    private readonly ILogger<MarketplaceWriteTools> _logger;

    public MarketplaceWriteTools(IMarketplaceReader reader, TicketContext context, ILogger<MarketplaceWriteTools> logger)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(logger);
        _reader = reader;
        _context = context;
        _logger = logger;
    }

    [McpServerTool(Name = IssueRefundName, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Asks a human to approve a refund to the customer for one of their orders. This tool does not move money: " +
        "it returns a refund proposal for the part of the order's paid amount that the platform still holds (pending or " +
        "on-hold payments) and that has not been refunded yet, and a human must approve it before any refund is " +
        "issued. Only the client of the order can ask; " +
        "the amount is always computed from the order, never chosen. When the payment was already released to the " +
        "freelancer, a refund can only be proposed while a dispute the client opened on the order is open, and it " +
        "then needs two approvers and covers the part of the released payments not refunded yet. " +
        "Returns 'Order not found.' when the order does not exist or the customer is not a party to it.")]
    public async Task<CallToolResult> IssueRefundAsync(
        [Description("The order id, for example ord-1001.")] string orderId,
        [Description("Why the customer wants a refund, in one or two sentences (at most 500 characters).")] string reason,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!ToolHelpers.IsValidId(orderId))
        {
            return Outcome("invalid_argument", InvalidOrderIdMessage);
        }

        if (!IsValidReason(reason))
        {
            return Outcome("invalid_argument", InvalidReasonMessage);
        }

        Order? order;
        IReadOnlyList<Payment> payments = [];
        try
        {
            order = await _reader.GetOrderAsync(_context.TenantId, orderId, cancellationToken);
            // RefundEligibility.OrderStatuses covers Disputed, so this read also serves a clawback.
            if (order is not null && IsClient(order) && RefundEligibility.OrderStatuses.Contains(order.Status))
            {
                payments = await _reader.GetOrderPaymentsAsync(_context.TenantId, order.Id, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogBackendError(_logger, IssueRefundName, exception.GetType().FullName, _context.TenantId);
            return ToolHelpers.Error(BackendErrorMessage);
        }

        if (order is null || !ToolHelpers.IsParty(order, _context.RequesterId))
        {
            return Outcome("not_found", OrderNotFoundMessage);
        }

        if (!IsClient(order))
        {
            return Outcome("not_client", NotClientMessage);
        }

        // Held funds first: a clawback is proposed only when a disputed order has no held payment left.
        var kind = RefundKind;
        var eligible = RefundEligibility.OrderStatuses.Contains(order.Status)
            ? payments.Where(payment => RefundEligibility.PaymentStatuses.Contains(payment.Status) && HasRemainder(payment)).ToArray()
            : [];
        if (eligible.Length == 0 && RefundEligibility.ClawbackOrderStatuses.Contains(order.Status))
        {
            var released = payments
                .Where(payment => RefundEligibility.ClawbackPaymentStatuses.Contains(payment.Status) && HasRemainder(payment))
                .ToArray();
            // The Disputed status alone is not enough: the order also needs an Open dispute record that its client
            // opened. The client's history holds the disputes on every order of theirs, this one included.
            UserHistory? history = null;
            if (released.Length > 0)
            {
                try
                {
                    history = await _reader.GetUserHistoryAsync(_context.TenantId, _context.RequesterId, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    LogBackendError(_logger, IssueRefundName, exception.GetType().FullName, _context.TenantId);
                    return ToolHelpers.Error(BackendErrorMessage);
                }
            }

            if (history is not null && RefundEligibility.HasClawbackDispute(order.Id, order.ClientId, history.Disputes))
            {
                kind = ClawbackKind;
                eligible = released;
            }
        }

        if (eligible.Length == 0
            || eligible.Any(payment => !string.Equals(payment.Currency, order.Currency, StringComparison.Ordinal)))
        {
            return Outcome("not_refundable", NotRefundableMessage);
        }

        var isClawback = kind == ClawbackKind;
        // The reader returns payments oldest first; keep that order.
        var proposal = new RefundProposalView(
            PendingApprovalStatus,
            kind,
            order.Id,
            eligible.Select(payment => payment.Id).ToArray(),
            eligible.Sum(payment => payment.RemainingAmount),
            order.Currency,
            reason.Trim(),
            isClawback ? ClawbackProposalMessage : ProposalMessage);

        LogOutcome(_logger, IssueRefundName, isClawback ? "proposed_clawback" : "proposed", _context.TenantId);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(proposal, JsonOptions) }],
        };
    }

    /// <summary>Not blank, at most 500 characters after trimming, and no control character other than a line feed.</summary>
    private static bool IsValidReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        return reason.Trim().Length <= MaxReasonLength
            && !reason.Any(character => char.IsControl(character) && character != '\n');
    }

    // A payment with nothing left is Refunded in any correct backend; this is defence in depth.
    private static bool HasRemainder(Payment payment) => payment.RemainingAmount > 0;

    private bool IsClient(Order order) => string.Equals(order.ClientId, _context.RequesterId, StringComparison.Ordinal);

    private CallToolResult Outcome(string outcome, string message)
    {
        LogOutcome(_logger, IssueRefundName, outcome, _context.TenantId);
        return ToolHelpers.Error(message);
    }

    // Logs the tool, the tenant and the outcome only: never the order id, the reason or the amount.
    [LoggerMessage(Level = LogLevel.Information, Message = "Tool {Tool} for tenant {TenantId}: {Outcome}")]
    private static partial void LogOutcome(ILogger logger, string tool, string outcome, string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool {Tool} for tenant {TenantId}: backend_error ({ErrorType})")]
    private static partial void LogBackendError(ILogger logger, string tool, string? errorType, string tenantId);
}
