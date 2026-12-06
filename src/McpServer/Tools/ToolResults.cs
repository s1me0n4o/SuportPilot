using SupportPilot.Marketplace;

namespace SupportPilot.McpServer.Tools;

// What the tools return to the model. Each view maps the domain record field by field and leaves out TenantId:
// the tenant is fixed by the ticket context, so the model never needs it. Enums serialize as their names.

/// <summary>An order with the ids, statuses and refunded amounts of its payments, oldest payment first.</summary>
public sealed record OrderView(
    string Id,
    string Title,
    string ClientId,
    string FreelancerId,
    decimal Amount,
    string Currency,
    OrderStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset DueAt,
    DateTimeOffset? DeliveredAt,
    IReadOnlyList<PaymentSummary> Payments)
{
    public static OrderView From(Order order, IEnumerable<Payment> payments) => new(
        order.Id, order.Title, order.ClientId, order.FreelancerId, order.Amount, order.Currency, order.Status,
        order.CreatedAt, order.DueAt, order.DeliveredAt,
        payments.Select(payment => new PaymentSummary(payment.Id, payment.Status, payment.RefundedAmount)).ToArray());
}

public sealed record PaymentSummary(string Id, PaymentStatus Status, decimal RefundedAmount);

/// <summary>
/// A payment; <see cref="HoldReason"/> and <see cref="ExpectedReleaseAt"/> are set when it is on hold.
/// <see cref="RefundedAmount"/> is how much of <see cref="Amount"/> has been refunded so far.
/// </summary>
public sealed record PaymentView(
    string Id,
    string OrderId,
    decimal Amount,
    string Currency,
    PaymentStatus Status,
    DateTimeOffset CreatedAt,
    string? HoldReason,
    DateTimeOffset? ExpectedReleaseAt,
    DateTimeOffset? ReleasedAt,
    decimal RefundedAmount)
{
    public static PaymentView From(Payment payment) => new(
        payment.Id, payment.OrderId, payment.Amount, payment.Currency, payment.Status, payment.CreatedAt,
        payment.HoldReason, payment.ExpectedReleaseAt, payment.ReleasedAt, payment.RefundedAmount);
}

/// <summary>
/// The requester's profile, orders (newest first) and the disputes on those orders (newest first). Orders are
/// <see cref="OrderSummary"/>, an <see cref="OrderView"/> without payments: <c>get_order</c> returns the payments
/// of one order.
/// </summary>
public sealed record UserHistoryView(
    UserView User,
    IReadOnlyList<OrderSummary> Orders,
    IReadOnlyList<DisputeView> Disputes)
{
    public static UserHistoryView From(UserHistory history) => new(
        UserView.From(history.User),
        history.Orders.Select(OrderSummary.From).ToArray(),
        history.Disputes.Select(DisputeView.From).ToArray());
}

public sealed record UserView(string Id, string DisplayName, UserRole Role, string Country, DateTimeOffset JoinedAt)
{
    public static UserView From(MarketplaceUser user) =>
        new(user.Id, user.DisplayName, user.Role, user.Country, user.JoinedAt);
}

public sealed record OrderSummary(
    string Id,
    string Title,
    string ClientId,
    string FreelancerId,
    decimal Amount,
    string Currency,
    OrderStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset DueAt,
    DateTimeOffset? DeliveredAt)
{
    public static OrderSummary From(Order order) => new(
        order.Id, order.Title, order.ClientId, order.FreelancerId, order.Amount, order.Currency, order.Status,
        order.CreatedAt, order.DueAt, order.DeliveredAt);
}

public sealed record DisputeView(
    string Id,
    string OrderId,
    string OpenedById,
    string Reason,
    DisputeStatus Status,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ResolvedAt,
    string? Resolution)
{
    public static DisputeView From(Dispute dispute) => new(
        dispute.Id, dispute.OrderId, dispute.OpenedById, dispute.Reason, dispute.Status, dispute.OpenedAt,
        dispute.ResolvedAt, dispute.Resolution);
}

/// <summary>
/// What <c>issue_refund</c> returns: a refund a human must approve. <see cref="Kind"/> is <c>refund</c> when
/// <see cref="PaymentIds"/> are the order's pending and on-hold payments, or <c>clawback</c> when they are the payments
/// of a disputed order already released to the freelancer (two approvers needed), each with something left to refund.
/// They are oldest first, and <see cref="Amount"/> is what is still refundable on them: the sum of their
/// <see cref="Payment.RemainingAmount"/>. No money has moved.
/// </summary>
public sealed record RefundProposalView(
    string Status,
    string Kind,
    string OrderId,
    IReadOnlyList<string> PaymentIds,
    decimal Amount,
    string Currency,
    string Reason,
    string Message);
