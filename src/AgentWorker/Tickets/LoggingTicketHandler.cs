using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tickets;

/// <summary>
/// Default handler: logs the ticket id and tenant id only, never the subject, body or requester id.
/// </summary>
public sealed class LoggingTicketHandler : ITicketHandler
{
    private readonly ILogger<LoggingTicketHandler> _logger;

    public LoggingTicketHandler(ILogger<LoggingTicketHandler> logger)
    {
        _logger = logger;
    }

    public Task HandleAsync(TicketSubmitted ticket, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Ticket {TicketId} for tenant {TenantId} received", ticket.TicketId, ticket.TenantId);
        return Task.CompletedTask;
    }
}
