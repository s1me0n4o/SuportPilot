using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tickets;

public sealed record TicketView(Guid Id, TicketStatus Status, string? Answer);
