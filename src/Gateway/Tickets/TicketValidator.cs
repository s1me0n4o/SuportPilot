using System.Text.RegularExpressions;

namespace SupportPilot.Gateway.Tickets;

public static partial class TicketValidator
{
    public const int MaxTenantIdLength = 63;
    public const int MaxSubjectLength = 200;
    public const int MaxBodyLength = 10_000;
    public const int MaxRequesterIdLength = 100;

    public const string SubjectKey = "subject";
    public const string BodyKey = "body";
    public const string RequesterIdKey = "requesterId";

    /// <summary>
    /// Validates a ticket submission. Returns an empty dictionary when valid, otherwise every error
    /// keyed by field (the tenant error is keyed by the header name). Values are not trimmed.
    /// </summary>
    public static IDictionary<string, string[]> Validate(string? tenantId, SubmitTicketRequest? request)
    {
        var errors = new Dictionary<string, string[]>();

        var tenantError = ValidateTenantId(tenantId);
        if (tenantError is not null)
        {
            errors[TicketEndpoints.TenantHeader] = [tenantError];
        }

        ValidateText(errors, SubjectKey, request?.Subject, MaxSubjectLength);
        ValidateText(errors, BodyKey, request?.Body, MaxBodyLength);

        var requesterId = request?.RequesterId;
        if (string.IsNullOrEmpty(requesterId))
        {
            errors[RequesterIdKey] = ["The requesterId field is required."];
        }
        else if (requesterId.Length > MaxRequesterIdLength)
        {
            errors[RequesterIdKey] = [$"The requesterId field must be at most {MaxRequesterIdLength} characters."];
        }
        else if (!RequesterIdPattern().IsMatch(requesterId))
        {
            errors[RequesterIdKey] = ["The requesterId field may contain only letters, digits and . _ @ : -"];
        }

        return errors;
    }

    /// <summary>
    /// Validates the <c>X-Tenant-Id</c> header value. Returns the error message, or null when valid.
    /// A header sent more than once arrives joined with commas, which the pattern rejects.
    /// </summary>
    public static string? ValidateTenantId(string? tenantId)
    {
        if (string.IsNullOrEmpty(tenantId))
        {
            return $"The {TicketEndpoints.TenantHeader} header is required.";
        }

        if (!TenantIdPattern().IsMatch(tenantId))
        {
            return $"The {TicketEndpoints.TenantHeader} header must be a lowercase slug of 1-{MaxTenantIdLength} characters (a-z, 0-9, '-'), sent once.";
        }

        return null;
    }

    private static void ValidateText(Dictionary<string, string[]> errors, string key, string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors[key] = [$"The {key} field is required."];
        }
        else if (value.Length > maxLength)
        {
            errors[key] = [$"The {key} field must be at most {maxLength} characters."];
        }
        else if (value.Contains('\0'))
        {
            // PostgreSQL text cannot store NUL, so reject it here instead of failing in the store.
            errors[key] = [$"The {key} field must not contain NUL characters."];
        }
    }

    // \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TenantIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._@:-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RequesterIdPattern();
}
