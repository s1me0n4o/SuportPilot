namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// The stored ticket behind a refund request: the customer's own subject and body, so an approver can check the
/// request's <see cref="RefundRequestView.Reason"/> (the customer's claim in the model's words) against what the customer
/// wrote. Subject and body are untrusted customer text.
/// </summary>
public sealed record RefundTicketView(Guid TicketId, string RequesterId, string Subject, string Body, DateTimeOffset CreatedAt);
