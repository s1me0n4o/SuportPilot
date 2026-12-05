using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// Answers a Pending ticket with the agent loop and stores the answer. The answerer gets the tenant id, requester id,
/// subject and body read from the tickets row (scoped to the message's ticket id and tenant id), never the message's
/// requester or text, so the McpServer's ticket context comes only from the stored row.
/// A ticket that is unknown for its tenant or already answered never reaches the model, so redeliveries
/// cost nothing.
/// The answer and its refund proposal (if any) are stored together, after the run has finished, so a failed run or a
/// redelivery before the commit leaves no refund request behind.
/// Model and store failures propagate, so the delivery handler retries or dead-letters the message.
/// Logs carry the ticket id and tenant id only, never the subject, body, answer or refund proposal.
/// </summary>
public sealed partial class AnsweringTicketHandler : ITicketHandler
{
    public const string RefundRequestCreated = "refund_request_created";
    public const string RefundRequestExists = "refund_request_exists";
    public const string RefundNothingLeft = "refund_nothing_left";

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
            ticket.TicketId, ticket.TenantId, answer.Text, answer.RefundProposal, _timeProvider.GetUtcNow(), cancellationToken);
        switch (saved)
        {
            case AnswerSaveResult.NotSaved:
                LogLostRace(_logger, ticket.TicketId, ticket.TenantId);
                break;
            case AnswerSaveResult.SavedWithRefundRequest:
                LogAnswered(_logger, ticket.TicketId, ticket.TenantId);
                LogRefundRequest(_logger, ticket.TicketId, ticket.TenantId, RefundRequestCreated);
                break;
            case AnswerSaveResult.RefundAlreadyPending:
                LogAnswered(_logger, ticket.TicketId, ticket.TenantId);
                LogRefundRequest(_logger, ticket.TicketId, ticket.TenantId, RefundRequestExists);
                break;
            case AnswerSaveResult.NothingLeftToRefund:
                LogAnswered(_logger, ticket.TicketId, ticket.TenantId);
                LogRefundRequest(_logger, ticket.TicketId, ticket.TenantId, RefundNothingLeft);
                break;
            default:
                LogAnswered(_logger, ticket.TicketId, ticket.TenantId);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ticket {TicketId} not found for tenant {TenantId}; skipping it")]
    private static partial void LogNotFound(ILogger logger, Guid ticketId, string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId} for tenant {TenantId} is already answered (status {Status}); skipping it")]
    private static partial void LogAlreadyAnswered(ILogger logger, Guid ticketId, string tenantId, TicketStatus status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId} for tenant {TenantId} answered")]
    private static partial void LogAnswered(ILogger logger, Guid ticketId, string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId} for tenant {TenantId}: {RefundOutcome}")]
    private static partial void LogRefundRequest(ILogger logger, Guid ticketId, string tenantId, string refundOutcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId} for tenant {TenantId} was answered by another delivery first; discarding this answer")]
    private static partial void LogLostRace(ILogger logger, Guid ticketId, string tenantId);
}
