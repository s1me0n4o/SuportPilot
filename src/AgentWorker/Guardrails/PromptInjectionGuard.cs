using System.Text.Json;

namespace SupportPilot.AgentWorker.Guardrails;

/// <summary>
/// The two screening points of the agent loop: the stored ticket (subject and body) before the loop starts, and the
/// arguments of each tool call the model requests before the call runs.
/// </summary>
public static class PromptInjectionGuard
{
    /// <summary>Screens the subject, then the body; returns the first flagged verdict, or <see cref="ScreenVerdict.Clean"/>.</summary>
    public static ScreenVerdict ScreenTicket(IPromptInjectionScreen screen, string subject, string body)
    {
        ArgumentNullException.ThrowIfNull(screen);
        var verdict = screen.Screen(subject);
        return verdict.Flagged ? verdict : screen.Screen(body);
    }

    /// <summary>
    /// Screens every key and every string value of a tool call's arguments, nested JSON objects and arrays included.
    /// Numbers, booleans and nulls are skipped; any other value is screened via <see cref="object.ToString"/>.
    /// Null or empty arguments are clean.
    /// </summary>
    public static ScreenVerdict ScreenToolArguments(IPromptInjectionScreen screen, IDictionary<string, object?>? arguments)
    {
        ArgumentNullException.ThrowIfNull(screen);
        if (arguments is null)
        {
            return ScreenVerdict.Clean;
        }

        foreach (var (key, value) in arguments)
        {
            var verdict = screen.Screen(key);
            if (verdict.Flagged)
            {
                return verdict;
            }

            verdict = ScreenValue(screen, value);
            if (verdict.Flagged)
            {
                return verdict;
            }
        }

        return ScreenVerdict.Clean;
    }

    private static ScreenVerdict ScreenValue(IPromptInjectionScreen screen, object? value) => value switch
    {
        null or bool => ScreenVerdict.Clean,
        string text => screen.Screen(text),
        JsonElement element => ScreenElement(screen, element),
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal => ScreenVerdict.Clean,
        _ => value.ToString() is { } text ? screen.Screen(text) : ScreenVerdict.Clean,
    };

    private static ScreenVerdict ScreenElement(IPromptInjectionScreen screen, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return screen.Screen(element.GetString()!);
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var verdict = screen.Screen(property.Name);
                    if (verdict.Flagged)
                    {
                        return verdict;
                    }

                    verdict = ScreenElement(screen, property.Value);
                    if (verdict.Flagged)
                    {
                        return verdict;
                    }
                }

                return ScreenVerdict.Clean;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var verdict = ScreenElement(screen, item);
                    if (verdict.Flagged)
                    {
                        return verdict;
                    }
                }

                return ScreenVerdict.Clean;
            default:
                return ScreenVerdict.Clean;
        }
    }
}
