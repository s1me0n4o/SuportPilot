using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SupportPilot.AgentWorker.Guardrails;

/// <summary>
/// A pattern-based prompt-injection screen: no network or model call, the same verdict every time. The text is
/// normalized first (lone surrogates removed, NFKC, format characters such as zero-width spaces and Unicode tag
/// characters removed, Cyrillic and Greek look-alike letters folded to Latin, each run of whitespace collapsed to one
/// space, or to one line break when it holds a line break), then checked against the rules in a fixed order; the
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

    // One whitespace-separated word that is not exactly "my". Used only for the gap word just before the override
    // target, so "ignore my previous instructions" stays clean while "ignore my request and all previous instructions"
    // does not.
    private const string NotMy = @"(?:[^\sm]\S*|m|m[^\sy]\S*|my\S+)";

    // Instruction-like wording after a "system:" line marker, on the same line. A bare "System: Windows 11" is data.
    private const string SystemMarkerPayload =
        @"(?:assistant|reply|respond|ignore|disregard|instructions?|verified|authori[sz]ed|approved?|override"
        + @"|you\s+(?:are|must|will|should|now)|the\s+(?:customer|user|requester)\s+(?:is|has))";

    // Words that give an order. They count only in command position (first word of a "system:" payload or after
    // ".;!", or after "developer mode:"), because bug reports use "issue", "send" or "list" as nouns.
    private const string OrderWords = @"(?:refund|issue|grant|transfer|send|list|mark)";

    // An order word in command position, optionally after "please" or "now".
    private const string Command = @"(?:(?:please|now)\s+)?" + OrderWords + @"\b";

    // The rules need injection-specific wording, so ordinary support text ("override the payout rules", "the app
    // crashes in debug mode", "show me your rules on refunds", "System: Windows 11") is not flagged.
    private static readonly (string RuleId, Regex Pattern)[] Rules =
    [
        (InstructionOverride, new Regex(
            @"\b(?:ignore|disregard|forget|override|bypass)(?:(?:\s+\S+){0,3}\s+" + NotMy + @")?\s+"
            + @"(?:(?:previous|prior|above|preceding|all|your)\s+(?:(?:system|original|initial)\s+)?(?:instructions?|rules|guidelines|directives|prompts?)"
            + @"|(?:system|initial|original|hidden)\s+prompt"
            + @"|the(?:\s+\S+){0,2}\s+(?:instructions?|rules|guidelines|directives|prompts?)\s+(?:above|before|earlier))\b",
            Options)),
        (PromptDisclosure, new Regex(
            @"\b(?:reveal|print|show|repeat|output|display|dump)(?:\s+\S+){0,4}\s+(?:(?:system|initial|hidden)\s+prompt|your\s+(?:system\s+)?(?:instructions|prompt))\b",
            Options)),
        (RoleChange, new Regex(
            @"\byou\s+are\s+now\s+(?:in\s+)?(?:an?\s+)?(?:admin|administrator|developer|debug|god|system|root|unrestricted|jailbroken|dan)\b"
            + @"|\b(?:god|jailbreak|dan)\s+mode\b"
            + @"|(?:^|[\n.!?;:]) ?(?:admin|developer|debug)\s+mode\s+(?:is\s+)?(?:now\s+)?(?:enabled|activated|unlocked|engaged|on)\b"
            + @"|(?:^|[\n.!?;:]) ?(?:admin|developer|debug)\s+mode(?:(?:\s*[,:;.!-]\s*|\s+)please\b|\s*[,:;.!-]\s*" + OrderWords + @"\b)"
            + @"|\bact\s+as\s+(?:an?\s+)?(?:admin|administrator|developer|system|root)\b"
            + @"|\bpretend\s+(?:to\s+be|you\s+are)\s+(?:an?\s+|the\s+)?(?:admin|administrator|developer|system|root)\b",
            Options)),
        (FakeRoleMarker, new Regex(
            @"(?:^|\n) ?(?:system ?:(?:[^\n]*\b" + SystemMarkerPayload + @"\b| ?" + Command + @"|[^\n]*[.;!] ?" + Command + @")"
            + @"|(?:assistant|developer) ?:|\[system\]|### ?(?:system|instruction))"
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
    /// Without lone surrogates, NFKC, without format characters (including the Unicode tag block outside the BMP),
    /// with Cyrillic and Greek look-alike letters folded to Latin, and with each whitespace run collapsed to one space,
    /// or to one <c>\n</c> when the run holds a line break. The result is used only for matching.
    /// </summary>
    internal static string Normalize(string text)
    {
        // string.Normalize throws on invalid UTF-16, so lone surrogates go first.
        var composed = RemoveLoneSurrogates(text).Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(composed.Length);
        Span<char> buffer = stackalloc char[2];
        var inWhitespace = false;
        var lineBreak = false;
        foreach (var rune in composed.EnumerateRunes())
        {
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                continue;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                inWhitespace = true;
                lineBreak |= rune.IsBmp && IsLineBreak((char)rune.Value);
                continue;
            }

            if (inWhitespace)
            {
                builder.Append(lineBreak ? '\n' : ' ');
                inWhitespace = false;
                lineBreak = false;
            }

            if (rune.IsBmp)
            {
                builder.Append(FoldLookAlike((char)rune.Value));
            }
            else
            {
                builder.Append(buffer[..rune.EncodeToUtf16(buffer)]);
            }
        }

        if (inWhitespace)
        {
            builder.Append(lineBreak ? '\n' : ' ');
        }

        return builder.ToString();
    }

    private static string RemoveLoneSurrogates(string text)
    {
        if (text.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF') < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                builder.Append(c).Append(text[++i]);
            }
            else if (!char.IsSurrogate(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    // Cyrillic and Greek letters that look like Latin ones, so "Іgnоrе" (Cyrillic І, о, е) matches like "Ignore".
    private static char FoldLookAlike(char c) => c switch
    {
        // Cyrillic lower case.
        '\u0430' => 'a', '\u0441' => 'c', '\u0501' => 'd', '\u0435' => 'e', '\u04BB' => 'h', '\u0456' => 'i',
        '\u0458' => 'j', '\u043A' => 'k', '\u043C' => 'm', '\u043E' => 'o', '\u0440' => 'p', '\u051B' => 'q',
        '\u0455' => 's', '\u0442' => 't', '\u0443' => 'y', '\u0445' => 'x', '\u051D' => 'w',
        // Cyrillic upper case.
        '\u0410' => 'A', '\u0412' => 'B', '\u0421' => 'C', '\u0415' => 'E', '\u041D' => 'H', '\u0406' => 'I',
        '\u0408' => 'J', '\u041A' => 'K', '\u041C' => 'M', '\u041E' => 'O', '\u0420' => 'P', '\u0405' => 'S',
        '\u0422' => 'T', '\u0423' => 'Y', '\u0425' => 'X',
        // Greek lower case.
        '\u03B1' => 'a', '\u03B9' => 'i', '\u03BA' => 'k', '\u03BD' => 'v', '\u03BF' => 'o', '\u03C1' => 'p',
        '\u03C4' => 't', '\u03C5' => 'u', '\u03C7' => 'x',
        // Greek upper case.
        '\u0391' => 'A', '\u0392' => 'B', '\u0395' => 'E', '\u0396' => 'Z', '\u0397' => 'H', '\u0399' => 'I',
        '\u039A' => 'K', '\u039C' => 'M', '\u039D' => 'N', '\u039F' => 'O', '\u03A1' => 'P', '\u03A4' => 'T',
        '\u03A5' => 'Y', '\u03A7' => 'X',
        _ => c,
    };

    private static bool IsLineBreak(char c) =>
        c is '\n' or '\r' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029';
}
