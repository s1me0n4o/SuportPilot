using Microsoft.Extensions.Options;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tickets;

/// <summary>
/// Handles one delivery from the submitted queue: parse, validate, run the <see cref="ITicketHandler"/>
/// with a timeout, then ack, retry, dead-letter or requeue. A retry or dead-letter copy is always
/// published (and confirmed) before the original is acked, so a message is never lost.
/// Logs carry ids and exception types only, never ticket content or exception messages.
/// </summary>
public sealed class TicketDeliveryHandler
{
    private readonly ITicketHandler _handler;
    private readonly TicketConsumerOptions _options;
    private readonly TicketTopology _topology;
    private readonly ILogger<TicketDeliveryHandler> _logger;

    public TicketDeliveryHandler(
        ITicketHandler handler,
        IOptions<TicketConsumerOptions> options,
        TicketTopology topology,
        ILogger<TicketDeliveryHandler> logger)
    {
        _handler = handler;
        _options = options.Value;
        _topology = topology;
        _logger = logger;
    }

    public async Task HandleAsync(TicketDelivery delivery, IDeliveryChannel channel, CancellationToken stoppingToken)
    {
        var messageId = delivery.Properties.MessageId;
        var attempt = TicketHeaders.ReadAttempt(delivery.Properties);

        var ticket = TryParse(delivery.Body);
        if (ticket is null)
        {
            _logger.LogWarning(
                "Message {MessageId} is not a valid ticket; dead-lettering it (attempt {Attempt})",
                messageId, attempt);
            await RepublishThenAckAsync(delivery, channel, _topology.DeadLetterQueue, new Dictionary<string, object?>
            {
                [TicketHeaders.Attempt] = attempt,
                [TicketHeaders.DeadLetterReason] = TicketHeaders.ReasonInvalidMessage,
            }, stoppingToken);
            return;
        }

        string errorType;
        using (var handlerCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            handlerCts.CancelAfter(_options.HandlerTimeout);
            try
            {
                await _handler.HandleAsync(ticket, handlerCts.Token);
                _logger.LogInformation(
                    "Message {MessageId} handled: ticket {TicketId} for tenant {TenantId} (attempt {Attempt})",
                    messageId, ticket.TicketId, ticket.TenantId, attempt);
                await SettleAsync(() => channel.AckAsync(delivery.DeliveryTag, CancellationToken.None), messageId);
                return;
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown: give the message back without consuming the attempt.
                _logger.LogInformation(
                    "Shutting down while handling message {MessageId} (ticket {TicketId}, tenant {TenantId}); requeueing it",
                    messageId, ticket.TicketId, ticket.TenantId);
                await SettleAsync(() => channel.NackAsync(delivery.DeliveryTag, requeue: true, CancellationToken.None), messageId);
                return;
            }
            catch (Exception exception)
            {
                errorType = handlerCts.IsCancellationRequested
                    ? TicketHeaders.ErrorTypeTimeout
                    : exception.GetType().FullName ?? exception.GetType().Name;
            }
        }

        if (attempt < _options.MaxAttempts)
        {
            var retryQueue = _topology.RetryQueueFor(attempt);
            _logger.LogWarning(
                "Handler failed for message {MessageId} (ticket {TicketId}, tenant {TenantId}) on attempt {Attempt} with {ErrorType}; retrying via {RetryQueue}",
                messageId, ticket.TicketId, ticket.TenantId, attempt, errorType, retryQueue);
            await RepublishThenAckAsync(delivery, channel, retryQueue, new Dictionary<string, object?>
            {
                [TicketHeaders.Attempt] = attempt + 1,
                [TicketHeaders.ErrorType] = errorType,
            }, stoppingToken);
        }
        else
        {
            _logger.LogError(
                "Handler failed for message {MessageId} (ticket {TicketId}, tenant {TenantId}) on attempt {Attempt} with {ErrorType}; no attempts left, dead-lettering it",
                messageId, ticket.TicketId, ticket.TenantId, attempt, errorType);
            await RepublishThenAckAsync(delivery, channel, _topology.DeadLetterQueue, new Dictionary<string, object?>
            {
                [TicketHeaders.Attempt] = attempt,
                [TicketHeaders.DeadLetterReason] = TicketHeaders.ReasonMaxAttempts,
                [TicketHeaders.ErrorType] = errorType,
            }, stoppingToken);
        }
    }

    private static TicketSubmitted? TryParse(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty)
        {
            return null;
        }

        TicketSubmitted ticket;
        try
        {
            ticket = TicketSubmitted.FromUtf8Json(body.Span);
        }
        catch (Exception)
        {
            // Parsing is deterministic: any failure (malformed JSON, invalid UTF-8, wrong types)
            // will fail again, so the message is not retried.
            return null;
        }

        var valid = ticket.TicketId != Guid.Empty
            && !string.IsNullOrWhiteSpace(ticket.TenantId)
            && !string.IsNullOrWhiteSpace(ticket.RequesterId)
            && !string.IsNullOrWhiteSpace(ticket.Subject)
            && !string.IsNullOrWhiteSpace(ticket.Body);
        return valid ? ticket : null;
    }

    private async Task RepublishThenAckAsync(
        TicketDelivery delivery,
        IDeliveryChannel channel,
        string queue,
        IReadOnlyDictionary<string, object?> headers,
        CancellationToken stoppingToken)
    {
        var properties = TicketHeaders.CopyForRepublish(delivery.Properties);
        foreach (var (key, value) in headers)
        {
            properties.Headers![key] = value;
        }

        try
        {
            using var publishCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            publishCts.CancelAfter(_options.PublishTimeout);
            await channel.PublishAsync(queue, properties, delivery.Body, publishCts.Token);
        }
        catch (Exception exception)
        {
            // Not confirmed: keep the original by requeueing it instead of acking.
            _logger.LogError(
                "Publishing message {MessageId} to {Queue} failed with {ErrorType}; requeueing the original",
                delivery.Properties.MessageId, queue, exception.GetType().FullName);
            await SettleAsync(() => channel.NackAsync(delivery.DeliveryTag, requeue: true, CancellationToken.None), delivery.Properties.MessageId);
            return;
        }

        await SettleAsync(() => channel.AckAsync(delivery.DeliveryTag, CancellationToken.None), delivery.Properties.MessageId);
    }

    private async Task SettleAsync(Func<Task> settle, string? messageId)
    {
        try
        {
            await settle();
        }
        catch (Exception exception)
        {
            // The broker redelivers an unsettled message when the channel closes.
            _logger.LogError(
                "Settling message {MessageId} failed with {ErrorType}; the broker will redeliver it",
                messageId, exception.GetType().FullName);
        }
    }
}
