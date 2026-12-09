using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tickets;

public static partial class TicketEndpoints
{
    public const string Path = "/tickets";
    public const string UnavailableTitle = "The ticket could not be accepted. Try again later.";
    public const string ReadUnavailableTitle = "The ticket could not be read. Try again later.";

    private const string LoggerCategory = "SupportPilot.Gateway.Tickets.TicketEndpoints";

    public static IEndpointRouteBuilder MapTicketEndpoints(this IEndpointRouteBuilder app)
    {
        var maxRequestBodySize = app.ServiceProvider.GetRequiredService<IOptions<TicketOptions>>().Value.MaxRequestBodySize;
        app.MapPost(Path, SubmitAsync)
            .WithMetadata(new RequestSizeLimitAttribute(maxRequestBodySize))
            .RequireAuthorization(AuthorizationPolicies.Tickets);
        app.MapGet($"{Path}/{{id:guid}}", GetAsync)
            .RequireAuthorization(AuthorizationPolicies.Tickets);
        return app;
    }

    private static async Task<IResult> SubmitAsync(
        HttpContext context,
        SubmitTicketRequest request,
        ITicketStore store,
        ITicketPublisher publisher,
        TimeProvider timeProvider,
        IOptions<TicketOptions> options,
        ILoggerFactory loggerFactory)
    {
        // The tenant comes only from the authenticated API key, never from the request.
        var tenantId = TenantClaims.GetTenantId(context.User);

        var errors = TicketValidator.Validate(request);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var ticket = new Ticket(
            Guid.CreateVersion7(),
            tenantId,
            request.RequesterId!,
            request.Subject!,
            request.Body!,
            TicketStatus.Pending,
            timeProvider.GetUtcNow());

        var requestAborted = context.RequestAborted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        timeout.CancelAfter(options.Value.DependencyTimeout);

        try
        {
            await store.AddAsync(ticket, timeout.Token);
        }
        catch (Exception exception) when (!requestAborted.IsCancellationRequested)
        {
            LogNotAccepted(loggerFactory.CreateLogger(LoggerCategory), exception, ticket.TenantId, ticket.Id);
            return Results.Problem(title: UnavailableTitle, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // The stored row is the outbox entry (published_at NULL): from here on the ticket is accepted. When the inline
        // publish or the mark fails, the outbox relay publishes it later, so the client still gets 202 and does not retry
        // (a retry would create a second ticket).
        var published = false;
        try
        {
            await publisher.PublishAsync(
                new TicketSubmitted(ticket.Id, ticket.TenantId, ticket.RequesterId, ticket.Subject, ticket.Body, ticket.CreatedAt),
                timeout.Token);
            published = true;
            await store.MarkPublishedAsync(ticket.Id, timeProvider.GetUtcNow(), timeout.Token);
        }
        catch (Exception exception) when (!requestAborted.IsCancellationRequested)
        {
            var logger = loggerFactory.CreateLogger(LoggerCategory);
            if (published)
            {
                LogNotMarked(logger, ticket.TenantId, ticket.Id, exception.GetType().FullName);
            }
            else
            {
                LogNotPublished(logger, ticket.TenantId, ticket.Id, exception.GetType().FullName);
            }
        }

        return Results.Accepted($"{Path}/{ticket.Id}", new SubmitTicketResponse(ticket.Id, ticket.Status.ToString()));
    }

    private static async Task<IResult> GetAsync(
        HttpContext context,
        Guid id,
        ITicketStore store,
        IOptions<TicketOptions> options,
        ILoggerFactory loggerFactory)
    {
        var tenantId = TenantClaims.GetTenantId(context.User);

        var requestAborted = context.RequestAborted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        timeout.CancelAfter(options.Value.DependencyTimeout);

        TicketView? ticket;
        try
        {
            ticket = await store.GetAsync(id, tenantId, timeout.Token);
        }
        catch (Exception exception) when (!requestAborted.IsCancellationRequested)
        {
            LogNotRead(loggerFactory.CreateLogger(LoggerCategory), tenantId, id, exception.GetType().FullName);
            return Results.Problem(title: ReadUnavailableTitle, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // The same bodiless 404 for an unknown id and for another tenant's ticket, so ids cannot be probed.
        if (ticket is null)
        {
            return Results.NotFound();
        }

        var answer = ticket.Status == TicketStatus.Answered ? ticket.Answer : null;
        return Results.Ok(new TicketResponse(ticket.Id, ticket.Status.ToString(), answer));
    }

    // Logs ids only: never the subject or body.
    [LoggerMessage(Level = LogLevel.Error, Message = "Ticket {TicketId} for tenant {TenantId} could not be accepted.")]
    private static partial void LogNotAccepted(ILogger logger, Exception exception, string tenantId, Guid ticketId);

    // Logs ids and the exception type only: never the subject, body or exception message.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Ticket {TicketId} for tenant {TenantId} was stored but not published ({ErrorType}); the outbox relay will publish it.")]
    private static partial void LogNotPublished(ILogger logger, string tenantId, Guid ticketId, string? errorType);

    // Logs ids and the exception type only: never the subject, body or exception message.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Ticket {TicketId} for tenant {TenantId} was published but not marked ({ErrorType}); the outbox relay may publish it again.")]
    private static partial void LogNotMarked(ILogger logger, string tenantId, Guid ticketId, string? errorType);

    // Logs ids and the exception type only: never the answer or the exception message.
    [LoggerMessage(Level = LogLevel.Error, Message = "Ticket {TicketId} for tenant {TenantId} could not be read ({ErrorType}).")]
    private static partial void LogNotRead(ILogger logger, string tenantId, Guid ticketId, string? errorType);
}
