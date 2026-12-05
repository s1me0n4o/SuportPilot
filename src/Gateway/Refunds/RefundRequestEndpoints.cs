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
/// <c>{}</c>, approves the full amount); every approval of one request must approve the same amount.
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
    public const string AmountTooHighTitle = "The approved amount must be more than zero and at most the requested amount.";
    public const string AmountDiffersTitle =
        "Every approval must approve the same amount. Approve the amount of the first approval, or reject the request.";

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
        return app;
    }

    private static async Task<IResult> ApproveAsync(
        HttpContext context, Guid id, IRefundRequestStore store, RefundApprovalPolicy policy, TimeProvider timeProvider,
        IOptions<TicketOptions> options, ILoggerFactory loggerFactory)
    {
        // The body is validated before the store is called.
        var (body, error) = await ReadApproveBodyAsync(context);
        if (error is not null)
        {
            return error;
        }

        return await DecideAsync(context, id, RefundAction.Approve, body!.Amount, store, policy, timeProvider, options, loggerFactory);
    }

    // A reject has no amount: any body is ignored.
    private static Task<IResult> RejectAsync(
        HttpContext context, Guid id, IRefundRequestStore store, RefundApprovalPolicy policy, TimeProvider timeProvider,
        IOptions<TicketOptions> options, ILoggerFactory loggerFactory) =>
        DecideAsync(context, id, RefundAction.Reject, null, store, policy, timeProvider, options, loggerFactory);

    /// <summary>
    /// Reads the optional approve body. An empty body approves the full amount. A non-empty body needs a JSON content
    /// type (415 otherwise) and must be a JSON object whose only property is <c>amount</c>, a JSON number above zero with
    /// at most two decimal places (400 otherwise, malformed JSON included). A body over
    /// <see cref="MaxApproveBodySize"/> gets 413.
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

                amount = value;
            }

            return (new ApproveRefundBody(amount), null);
        }
    }

    private static IResult InvalidBody(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [AmountKey] = [message] });

    private static async Task<IResult> ListAsync(
        HttpContext context,
        IRefundRequestStore store,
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

        return Results.Ok(new RefundRequestListResponse(
            requests.Select(request => RefundRequestResponse.From(request, tenantId, policy)).ToArray()));
    }

    private static async Task<IResult> DecideAsync(
        HttpContext context,
        Guid id,
        RefundAction action,
        decimal? amount,
        IRefundRequestStore store,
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
                return Results.Ok(RefundRequestResponse.From(decided.Request, tenantId, policy));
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Refund requests for tenant {TenantId} could not be listed ({ErrorType}).")]
    private static partial void LogNotListed(ILogger logger, string tenantId, string? errorType);
}

/// <summary>
/// Optional body of <c>POST /refund-requests/{id}/approve</c>. <see cref="Amount"/> is the amount to approve, at most the
/// proposed amount; null approves the full amount.
/// </summary>
public sealed record ApproveRefundBody(decimal? Amount);
