using System.Text.RegularExpressions;

namespace SupportPilot.Gateway.Tickets;

public static partial class TicketValidator
{
    public const int MaxSubjectLength = 200;
    public const int MaxBodyLength = 10_000;
    public const int MaxRequesterIdLength = 100;

    public const string SubjectKey = "subject";
    public const string BodyKey = "body";
    public const string RequesterIdKey = "requesterId";

    /// <summary>
    /// Validates a ticket submission. Returns an empty dictionary when valid, otherwise every error
    /// keyed by field. Values are not trimmed. The tenant is not validated here: it comes from the API key.
    /// </summary>
    public static IDictionary<string, string[]> Validate(SubmitTicketRequest? request)
    {
        var errors = new Dictionary<string, string[]>();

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

    [GeneratedRegex(@"^[A-Za-z0-9._@:-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RequesterIdPattern();
}
