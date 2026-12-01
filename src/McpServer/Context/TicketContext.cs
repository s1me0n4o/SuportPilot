namespace SupportPilot.McpServer.Context;

/// <summary>
/// The ticket the server process works for: the tenant and the requester every tool is scoped to.
/// It is set once at startup from configuration and is never a tool parameter.
/// </summary>
public sealed record TicketContext(string TenantId, string RequesterId);
