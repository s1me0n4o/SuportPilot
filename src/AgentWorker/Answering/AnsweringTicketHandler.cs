using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// Answers a Pending ticket with the agent loop and stores the answer. The answerer gets the tenant id, requester id,
/// subject and body read from the tickets row (scoped to the message's ticket id and tenant id), never the message's
/// requester or text, so the McpServer's ticket context comes only from the stored row.
/// A ticket that is unknown for its tenant or already answered never reaches the model, so redeliveries
/// cost nothing.
/// Model and store failures propagate, so the delivery handler retries or dead-letters the message.
/// Logs carry the ticket id and tenant id only, never the subject, body or answer.
/// </summary>
public sealed partial class AnsweringTicketHandler : ITicketHandler
{
    private readonly ITicketAnswerStore _store;
    private readonly ITicketAnswerer _answerer;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AnsweringTicketHandler> _logger;

    public AnsweringTicketHandler(
        ITicketAnswerStore store,
        ITicketAnswerer answerer,
        TimeProvider timeProvider,
        ILogger<AnsweringTicketHandler> logger)
    {
        _store = store;
        _answerer = answerer;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task HandleAsync(TicketSubmitted ticket, CancellationToken cancellationToken)
    {
        var stored = await _store.GetAsync(ticket.TicketId, ticket.TenantId, cancellationToken);
        if (stored is null)
        {
            // A retry cannot help: ack the message.
            LogNotFound(_logger, ticket.TicketId, ticket.TenantId);
            return;
        }

        if (stored.Status != TicketStatus.Pending)
        {
            LogAlreadyAnswered(_logger, ticket.TicketId, ticket.TenantId, stored.Status);
            return;
        }

        // Answer for the tenant, requester and text stored for this ticket, never the values carried in the message.
        var answer = await _answerer.AnswerAsync(
            ticket with
            {
                TenantId = stored.TenantId,
                RequesterId = stored.RequesterId,
                Subject = stored.Subject,
                Body = stored.Body,
            },
            cancellationToken);

        var saved = await _store.SaveAnswerAsync(
            ticket.TicketId, ticket.TenantId, answer, _timeProvider.GetUtcNow(), cancellationToken);
        if (saved)
        {
            LogAnswered(_logger, ticket.TicketId, ticket.TenantId);
        }
        else
        {
            LogLostRace(_logger, ticket.TicketId, ticket.TenantId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ticket {TicketId} not found for tenant {TenantId}; skipping it")]
    private static partial void LogNotFound(ILogger logger, Guid ticketId, string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId} for tenant {TenantId} is already answered (status {Status}); skipping it")]
    private static partial void LogAlreadyAnswered(ILogger logger, Guid ticketId, string tenantId, TicketStatus status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId} for tenant {TenantId} answered")]
    private static partial void LogAnswered(ILogger logger, Guid ticketId, string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId} for tenant {TenantId} was answered by another delivery first; discarding this answer")]
    private static partial void LogLostRace(ILogger logger, Guid ticketId, string tenantId);
}
