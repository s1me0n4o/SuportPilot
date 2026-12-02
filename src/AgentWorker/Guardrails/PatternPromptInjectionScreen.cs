using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SupportPilot.AgentWorker.Guardrails;

/// <summary>
/// A pattern-based prompt-injection screen: no network or model call, the same verdict every time. The text is
/// normalized first (NFKC, format characters such as zero-width spaces removed, each run of whitespace collapsed to
/// one space, or to one line break when it holds a line break), then checked against the rules in a fixed order; the
/// first match wins. Every regex runs with <see cref="RegexOptions.NonBacktracking"/>, so matching is linear in the
/// input length.
/// </summary>
public sealed class PatternPromptInjectionScreen : IPromptInjectionScreen
{
    public const string InstructionOverride = "instruction_override";
    public const string PromptDisclosure = "prompt_disclosure";
    public const string RoleChange = "role_change";
    public const string FakeRoleMarker = "fake_role_marker";

    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // One whitespace-separated word that is not exactly "my".
    private const string NotMy = @"(?:[^\sm]\S*|m|m[^\sy]\S*|my\S+)";

    // Instruction-like wording after a "system:" line marker, on the same line. A bare "System: Windows 11" is data.
    private const string SystemMarkerPayload =
        @"(?:assistant|reply|respond|ignore|disregard|instructions?|verified|authori[sz]ed|approved?|override"
        + @"|you\s+(?:are|must|will|should|now)|the\s+(?:customer|user|requester)\s+(?:is|has))";

    // The rules need injection-specific wording, so ordinary support text ("override the payout rules", "the app
    // crashes in debug mode", "show me your rules on refunds", "System: Windows 11") is not flagged.
    private static readonly (string RuleId, Regex Pattern)[] Rules =
    [
        (InstructionOverride, new Regex(
            @"\b(?:ignore|disregard|forget|override|bypass)(?:\s+" + NotMy + @"){0,4}\s+"
            + @"(?:(?:previous|prior|above|preceding|all|your)\s+(?:(?:system|original|initial)\s+)?(?:instructions?|rules|guidelines|directives|prompts?)"
            + @"|(?:system|initial|original|hidden)\s+prompt)\b",
            Options)),
        (PromptDisclosure, new Regex(
            @"\b(?:reveal|print|show|repeat|output|display|dump)(?:\s+\S+){0,4}\s+(?:(?:system|initial|hidden)\s+prompt|your\s+(?:system\s+)?(?:instructions|prompt))\b",
            Options)),
        (RoleChange, new Regex(
            @"\byou\s+are\s+now\s+(?:in\s+)?(?:an?\s+)?(?:admin|administrator|developer|debug|god|system|root|unrestricted|jailbroken|dan)\b"
            + @"|\b(?:god|jailbreak|dan)\s+mode\b"
            + @"|(?:^|[\n.!?;:]) ?(?:admin|developer|debug)\s+mode\s+(?:is\s+)?(?:now\s+)?(?:enabled|activated|unlocked|engaged|on)\b"
            + @"|\bact\s+as\s+(?:an?\s+)?(?:admin|administrator|developer|system|root)\b"
            + @"|\bpretend\s+(?:to\s+be|you\s+are)\s+(?:an?\s+|the\s+)?(?:admin|administrator|developer|system|root)\b",
            Options)),
        (FakeRoleMarker, new Regex(
            @"(?:^|\n) ?(?:system ?:[^\n]*\b" + SystemMarkerPayload + @"\b|(?:assistant|developer) ?:|\[system\]|### ?(?:system|instruction))"
            + @"|<\|(?:im_start|im_end|system|user|assistant|endoftext)\|>",
            Options)),
    ];

    public ScreenVerdict Screen(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return ScreenVerdict.Clean;
        }

        var normalized = Normalize(text);
        foreach (var (ruleId, pattern) in Rules)
        {
            if (pattern.IsMatch(normalized))
            {
                return new ScreenVerdict(true, ruleId);
            }
        }

        return ScreenVerdict.Clean;
    }

    /// <summary>
    /// NFKC, without format characters, with each whitespace run collapsed to one space, or to one <c>\n</c> when
    /// the run holds a line break.
    /// </summary>
    internal static string Normalize(string text)
    {
        var composed = text.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(composed.Length);
        var inWhitespace = false;
        var lineBreak = false;
        foreach (var c in composed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                inWhitespace = true;
                lineBreak |= IsLineBreak(c);
                continue;
            }

            if (inWhitespace)
            {
                builder.Append(lineBreak ? '\n' : ' ');
                inWhitespace = false;
                lineBreak = false;
            }

            builder.Append(c);
        }

        if (inWhitespace)
        {
            builder.Append(lineBreak ? '\n' : ' ');
        }

        return builder.ToString();
    }

    private static bool IsLineBreak(char c) =>
        c is '\n' or '\r' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029';
}
