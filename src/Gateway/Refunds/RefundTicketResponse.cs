namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// Body of <c>GET /refund-requests/{id}/ticket</c>: the ticket behind a refund request. <see cref="Subject"/> and
/// <see cref="Body"/> are untrusted customer text, returned as stored.
/// </summary>
public sealed record RefundTicketResponse(Guid TicketId, string RequesterId, string Subject, string Body, DateTimeOffset CreatedAt)
{
    public static RefundTicketResponse From(RefundTicketView view) =>
        new(view.TicketId, view.RequesterId, view.Subject, view.Body, view.CreatedAt);
}
