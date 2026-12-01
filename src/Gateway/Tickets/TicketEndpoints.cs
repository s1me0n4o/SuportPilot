using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tickets;

public static partial class TicketEndpoints
{
    public const string Path = "/tickets";
    public const string TenantHeader = "X-Tenant-Id";
    public const string UnavailableTitle = "The ticket could not be accepted. Try again later.";
    public const string ReadUnavailableTitle = "The ticket could not be read. Try again later.";

    private const string LoggerCategory = "SupportPilot.Gateway.Tickets.TicketEndpoints";

    public static IEndpointRouteBuilder MapTicketEndpoints(this IEndpointRouteBuilder app)
    {
        var maxRequestBodySize = app.ServiceProvider.GetRequiredService<IOptions<TicketOptions>>().Value.MaxRequestBodySize;
        app.MapPost(Path, SubmitAsync)
            .WithMetadata(new RequestSizeLimitAttribute(maxRequestBodySize));
        app.MapGet($"{Path}/{{id:guid}}", GetAsync);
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
        // A header sent more than once is joined with commas, which the tenant pattern rejects.
        var tenantId = context.Request.Headers[TenantHeader].ToString();

        var errors = TicketValidator.Validate(tenantId, request);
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
            await publisher.PublishAsync(
                new TicketSubmitted(ticket.Id, ticket.TenantId, ticket.RequesterId, ticket.Subject, ticket.Body, ticket.CreatedAt),
                timeout.Token);
        }
        catch (Exception exception) when (!requestAborted.IsCancellationRequested)
        {
            LogNotAccepted(loggerFactory.CreateLogger(LoggerCategory), exception, ticket.TenantId, ticket.Id);
            return Results.Problem(title: UnavailableTitle, statusCode: StatusCodes.Status503ServiceUnavailable);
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
        var tenantId = context.Request.Headers[TenantHeader].ToString();

        var tenantError = TicketValidator.ValidateTenantId(tenantId);
        if (tenantError is not null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [TenantHeader] = [tenantError] });
        }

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

    // Logs ids and the exception type only: never the answer or the exception message.
    [LoggerMessage(Level = LogLevel.Error, Message = "Ticket {TicketId} for tenant {TenantId} could not be read ({ErrorType}).")]
    private static partial void LogNotRead(ILogger logger, string tenantId, Guid ticketId, string? errorType);
}
