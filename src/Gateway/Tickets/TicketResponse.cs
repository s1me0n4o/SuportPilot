namespace SupportPilot.Gateway.Tickets;

/// <summary>
/// Body of <c>GET /tickets/{id}</c>. <see cref="Answer"/> is null unless the ticket is answered.
/// </summary>
public sealed record TicketResponse(Guid Id, string Status, string? Answer);
