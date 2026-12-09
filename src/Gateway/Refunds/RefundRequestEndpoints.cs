using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

/// <summary>
/// The refund approval endpoints. Only <see cref="ApiKeyRole.RefundApprover"/> keys reach them, each limited by
/// <see cref="RateLimitPolicy"/>; the tenant, the approver (the person who holds the key) and the key name always come
/// from the key. A request above its tenant's threshold needs two different approvers. A decision only records that
/// humans approved or rejected the refund; the <c>RefundExecutionService</c> later executes Approved requests.
/// An approval may carry a JSON body <c>{"amount": 225.00}</c> to approve less than the proposed amount (none, or
/// <c>{}</c>, approves the full amount); every approval of one request must approve the same amount, and never more than
/// the order still has to refund (<see cref="AmountExceedsRemainingCode"/>). The list and decision responses show what
/// the order has already been refunded and what remains, read from the live marketplace (null when the read fails).
/// <c>GET /refund-requests/{id}/ticket</c> returns the subject and body of the ticket behind a request, so an approver
/// can check the request's reason against what the customer wrote.
/// </summary>
public static partial class RefundRequestEndpoints
{
    public const string Path = "/refund-requests";
    public const string RateLimitPolicy = "refund-approver-key";
    public const int ListLimit = 100;
    public const string AlreadyDecidedTitle = "The refund request has already been decided.";
    public const string SameApproverTitle = "A second, different approver must approve this refund request.";
    public const string ListUnavailableTitle = "The refund requests could not be read. Try again later.";
    public const string DecideUnavailableTitle = "The refund request could not be decided. Try again later.";
    public const string TicketUnavailableTitle = "The ticket could not be read. Try again later.";
    public const string AmountTooHighTitle = "The approved amount must be more than zero and at most the requested amount.";
    public const string AmountDiffersTitle =
        "Every approval must approve the same amount. Approve the amount of the first approval, or reject the request.";
    public const string AmountExceedsRemainingTitle =
        "The approved amount is more than the order still has to refund. Approve at most the remaining amount, or reject the request.";

    /// <summary>The <c>code</c> of the 409 for an approval above the order's remaining refundable amount.</summary>
    public const string AmountExceedsRemainingCode = "amount_exceeds_remaining";

    /// <summary>The largest approve body, in bytes; a larger one gets 413.</summary>
    public const int MaxApproveBodySize = 1024;

    private const string AmountKey = "amount";

    private const string LoggerCategory = "SupportPilot.Gateway.Refunds.RefundRequestEndpoints";

    public static IEndpointRouteBuilder MapRefundRequestEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(Path)
            .RequireAuthorization(AuthorizationPolicies.RefundApprover)
            .RequireRateLimiting(RateLimitPolicy);
        group.MapGet(string.Empty, ListAsync);
        group.MapPost("/{id:guid}/approve", ApproveAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxApproveBodySize));
        group.MapPost("/{id:guid}/reject", RejectAsync);
        group.MapGet("/{id:guid}/ticket", GetTicketAsync);
        return app;
    }

    private static async Task<IResult> ApproveAsync(
        HttpContext context, Guid id, IRefundRequestStore store, IRefundBalanceReader balances, RefundApprovalPolicy policy,
        TimeProvider timeProvider, IOptions<TicketOptions> options, ILoggerFactory loggerFactory)
    {
        // The body is validated before the store is called.
        var (body, error) = await ReadApproveBodyAsync(context);
        if (error is not null)
        {
            return error;
        }

        return await DecideAsync(
            context, id, RefundAction.Approve, body!.Amount, store, balances, policy, timeProvider, options, loggerFactory);
    }

    // A reject has no amount: any body is ignored.
    private static Task<IResult> RejectAsync(
        HttpContext context, Guid id, IRefundRequestStore store, IRefundBalanceReader balances, RefundApprovalPolicy policy,
        TimeProvider timeProvider, IOptions<TicketOptions> options, ILoggerFactory loggerFactory) =>
        DecideAsync(context, id, RefundAction.Reject, null, store, balances, policy, timeProvider, options, loggerFactory);

    /// <summary>
    /// Reads the optional approve body. An empty body approves the full amount. A non-empty body needs a JSON content
    /// type (415 otherwise) and must be a JSON object whose only property is <c>amount</c>, a JSON number above zero with
    /// at most two decimal places (400 otherwise, malformed JSON included): <c>225.000</c> is 225.00, <c>225.001</c> gets
    /// 400. The amount is returned with exactly two decimal places. A body over <see cref="MaxApproveBodySize"/> gets 413.
    /// </summary>
    private static async Task<(ApproveRefundBody? Body, IResult? Error)> ReadApproveBodyAsync(HttpContext context)
    {
        byte[] bytes;
        try
        {
            using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
            bytes = buffer.ToArray();
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, Results.Problem(
                title: RequestBodySizeLimitMiddleware.TooLargeTitle, statusCode: StatusCodes.Status413PayloadTooLarge));
        }

        if (bytes.Length == 0)
        {
            return (new ApproveRefundBody(null), null);
        }

        if (!context.Request.HasJsonContentType())
        {
            return (null, Results.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType));
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            return (null, InvalidBody("The request body is not valid JSON."));
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, InvalidBody("The request body must be a JSON object."));
            }

            decimal? amount = null;
            foreach (var property in root.EnumerateObject())
            {
                if (!string.Equals(property.Name, AmountKey, StringComparison.Ordinal) || amount is not null)
                {
                    return (null, InvalidBody("The only allowed property is a single amount."));
                }

                if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDecimal(out var value))
                {
                    return (null, InvalidBody("The amount must be a number."));
                }

                if (value <= 0 || value != decimal.Round(value, 2))
                {
                    return (null, InvalidBody("The amount must be more than zero, with at most two decimal places."));
                }

                // Only the value counts: 225.000, 225.0 and 225 are all approved as 225.00, like numeric(12,2) stores them.
                amount = decimal.Round(value, 2) + 0.00m;
            }

            return (new ApproveRefundBody(amount), null);
        }
    }

    private static IResult InvalidBody(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [AmountKey] = [message] });

    /// <summary>
    /// The ticket behind the tenant's refund request, so an approver can check the request's reason against what the
    /// customer wrote. The same bodiless 404 for an unknown id and for another tenant's request.
    /// </summary>
    private static async Task<IResult> GetTicketAsync(
        HttpContext context, Guid id, IRefundRequestStore store, IOptions<TicketOptions> options, ILoggerFactory loggerFactory)
    {
        var tenantId = TenantClaims.GetTenantId(context.User);

        var requestAborted = context.RequestAborted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        timeout.CancelAfter(options.Value.DependencyTimeout);

        RefundTicketView? ticket;
        try
        {
            ticket = await store.GetTicketAsync(id, tenantId, timeout.Token);
        }
        catch (Exception exception) when (!requestAborted.IsCancellationRequested)
        {
            LogTicketNotRead(loggerFactory.CreateLogger(LoggerCategory), id, tenantId, exception.GetType().FullName);
            return Results.Problem(title: TicketUnavailableTitle, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return ticket is null ? Results.NotFound() : Results.Ok(RefundTicketResponse.From(ticket));
    }

    private static async Task<IResult> ListAsync(
        HttpContext context,
        IRefundRequestStore store,
        IRefundBalanceReader balances,
        RefundApprovalPolicy policy,
        IOptions<TicketOptions> options,
        ILoggerFactory loggerFactory)
    {
        var tenantId = TenantClaims.GetTenantId(context.User);

        var requestAborted = context.RequestAborted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        timeout.CancelAfter(options.Value.DependencyTimeout);

        IReadOnlyList<RefundRequestView> requests;
        try
        {
            requests = await store.ListPendingAsync(tenantId, ListLimit, timeout.Token);
        }
        catch (Exception exception) when (!requestAborted.IsCancellationRequested)
        {
            LogNotListed(loggerFactory.CreateLogger(LoggerCategory), tenantId, exception.GetType().FullName);
            return Results.Problem(title: ListUnavailableTitle, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var logger = loggerFactory.CreateLogger(LoggerCategory);
        var items = new List<RefundRequestResponse>(requests.Count);
        foreach (var request in requests)
        {
            var balance = await ReadBalanceAsync(balances, tenantId, request, logger, timeout.Token, requestAborted);
            items.Add(RefundRequestResponse.From(request, tenantId, policy, balance));
        }

        return Results.Ok(new RefundRequestListResponse(items));
    }

    /// <summary>
    /// The request's balance for a response, or null when it is unknown or the read fails (logged without the amounts):
    /// the response still works and never shows a guess. A cancelled request propagates.
    /// </summary>
    private static async Task<RefundBalance?> ReadBalanceAsync(
        IRefundBalanceReader balances,
        string tenantId,
        RefundRequestView request,
        ILogger logger,
        CancellationToken cancellationToken,
        CancellationToken requestAborted)
    {
        try
        {
            return await balances.ReadAsync(tenantId, request, cancellationToken);
        }
        catch (Exception exception) when (!requestAborted.IsCancellationRequested)
        {
            LogBalanceNotRead(logger, request.Id, tenantId, exception.GetType().FullName);
            return null;
        }
    }

    private static async Task<IResult> DecideAsync(
        HttpContext context,
        Guid id,
        RefundAction action,
        decimal? amount,
        IRefundRequestStore store,
        IRefundBalanceReader balances,
        RefundApprovalPolicy policy,
        TimeProvider timeProvider,
        IOptions<TicketOptions> options,
        ILoggerFactory loggerFactory)
    {
        // The tenant, the approver and the key name come only from the authenticated key, never from the request.
        var tenantId = TenantClaims.GetTenantId(context.User);
        var approver = TenantClaims.GetApprover(context.User);
        var keyName = TenantClaims.GetKeyName(context.User);
        var logger = loggerFactory.CreateLogger(LoggerCategory);

        var requestAborted = context.RequestAborted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        timeout.CancelAfter(options.Value.DependencyTimeout);

        RefundDecisionResult result;
        try
        {
            result = await store.DecideAsync(
                new RefundDecisionCommand(id, tenantId, action, approver, keyName, timeProvider.GetUtcNow(), amount), timeout.Token);
        }
        catch (Exception exception) when (!requestAborted.IsCancellationRequested)
        {
            LogNotDecided(logger, id, tenantId, action, keyName, exception.GetType().FullName);
            return Results.Problem(title: DecideUnavailableTitle, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        switch (result)
        {
            case RefundDecisionResult.Decided decided:
                var status = decided.Request.Status;
                LogDecided(logger, id, tenantId, action, keyName, status,
                    status == RefundRequestStatus.Pending ? "awaiting_second_approval" : "decided");
                var balance = await ReadBalanceAsync(balances, tenantId, decided.Request, logger, timeout.Token, requestAborted);
                return Results.Ok(RefundRequestResponse.From(decided.Request, tenantId, policy, balance));
            case RefundDecisionResult.AlreadyDecided:
                LogOutcome(logger, id, tenantId, action, keyName, "already_decided");
                return Results.Problem(title: AlreadyDecidedTitle, statusCode: StatusCodes.Status409Conflict);
            case RefundDecisionResult.SameApprover:
                LogOutcome(logger, id, tenantId, action, keyName, "same_approver");
                return Results.Problem(title: SameApproverTitle, statusCode: StatusCodes.Status409Conflict);
            case RefundDecisionResult.AmountTooHigh:
                LogOutcome(logger, id, tenantId, action, keyName, "amount_too_high");
                return Results.Problem(title: AmountTooHighTitle, statusCode: StatusCodes.Status400BadRequest);
            case RefundDecisionResult.AmountDiffers:
                LogOutcome(logger, id, tenantId, action, keyName, "amount_differs");
                return Results.Problem(title: AmountDiffersTitle, statusCode: StatusCodes.Status409Conflict);
            case RefundDecisionResult.AmountExceedsRemaining exceeds:
                LogOutcome(logger, id, tenantId, action, keyName, AmountExceedsRemainingCode);
                // The approver may approve the remaining amount instead (or must reject when nothing is left).
                return Results.Problem(
                    title: AmountExceedsRemainingTitle,
                    statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?>
                    {
                        ["code"] = AmountExceedsRemainingCode,
                        ["remainingAmount"] = exceeds.RemainingAmount,
                    });
            default:
                // The same bodiless 404 for an unknown id and for another tenant's request, so ids cannot be probed.
                LogOutcome(logger, id, tenantId, action, keyName, "not_found");
                return Results.NotFound();
        }
    }

    // Logs ids, the tenant, the action, the key name and the outcome only: never the reason, the amount or an
    // exception message.
    [LoggerMessage(Level = LogLevel.Information, Message = "Refund request {RequestId} for tenant {TenantId}: {Action} by key {KeyName} applied, now {Status} ({Outcome}).")]
    private static partial void LogDecided(ILogger logger, Guid requestId, string tenantId, RefundAction action, string keyName, RefundRequestStatus status, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refund request {RequestId} for tenant {TenantId}: {Action} by key {KeyName} not applied ({Outcome}).")]
    private static partial void LogOutcome(ILogger logger, Guid requestId, string tenantId, RefundAction action, string keyName, string outcome);

    [LoggerMessage(Level = LogLevel.Error, Message = "Refund request {RequestId} for tenant {TenantId}: {Action} by key {KeyName} could not be stored ({ErrorType}).")]
    private static partial void LogNotDecided(ILogger logger, Guid requestId, string tenantId, RefundAction action, string keyName, string? errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund request {RequestId} for tenant {TenantId}: the order's refunded and remaining amounts could not be read ({ErrorType}).")]
    private static partial void LogBalanceNotRead(ILogger logger, Guid requestId, string tenantId, string? errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Refund requests for tenant {TenantId} could not be listed ({ErrorType}).")]
    private static partial void LogNotListed(ILogger logger, string tenantId, string? errorType);

    // Never the subject, the body or the exception message: they can hold customer text.
    [LoggerMessage(Level = LogLevel.Error, Message = "Refund request {RequestId} for tenant {TenantId}: the ticket could not be read ({ErrorType}).")]
    private static partial void LogTicketNotRead(ILogger logger, Guid requestId, string tenantId, string? errorType);
}

/// <summary>
/// Optional body of <c>POST /refund-requests/{id}/approve</c>. <see cref="Amount"/> is the amount to approve, at most the
/// proposed amount; null approves the full amount.
/// </summary>
public sealed record ApproveRefundBody(decimal? Amount);
