using System.Text.RegularExpressions;

namespace SupportPilot.AgentWorker.Tests;

/// <summary>
/// Checks that a number (an amount) never appears in log text as a number of its own.
/// A plain substring check is not enough: log lines carry ids (UUID v7 request ids, ticket ids, temp folder
/// names) whose hex digits can contain "250" or "450", so the check ignores digits that are part of a longer
/// word, such as "01a250da".
/// </summary>
internal static class LogAssert
{
    public static void DoesNotContainNumber(string number, string text)
    {
        var pattern = "(?<![0-9A-Za-z])" + Regex.Escape(number) + "(?![0-9A-Za-z])";
        var match = Regex.Match(text, pattern);
        Assert.False(match.Success, $"Expected no \"{number}\" in the text, but found it at {match.Index}: {text}");
    }
}
