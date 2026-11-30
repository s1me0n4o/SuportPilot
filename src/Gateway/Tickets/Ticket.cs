using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tickets;

public sealed record Ticket(
    Guid Id,
    string TenantId,
    string RequesterId,
    string Subject,
    string Body,
    TicketStatus Status,
    DateTimeOffset CreatedAt);
