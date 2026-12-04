using System.Text.RegularExpressions;

namespace SupportPilot.Gateway.Authentication;

/// <summary>
/// The approver rule: a handle or an email address of 1-64 characters, lowercase a-z, 0-9 and '.', '_', '@', '-',
/// starting with a letter or digit. Lowercase only, so "Jane" and "jane" cannot count as two approvers.
/// </summary>
public static partial class ApproverName
{
    public const int MaxLength = 64;

    public static bool IsValid(string? value) => value is not null && Pattern().IsMatch(value);

    // \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9._@-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
