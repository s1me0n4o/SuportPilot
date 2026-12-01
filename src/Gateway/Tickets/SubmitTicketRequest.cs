namespace SupportPilot.Gateway.Tickets;

/// <summary>
/// Body of <c>POST /tickets</c>. Any other JSON properties (tenantId, id, status, ...) are ignored:
/// the tenant comes from the API key and the id and status are set by the server.
/// </summary>
public sealed record SubmitTicketRequest(string? Subject, string? Body, string? RequesterId);
