namespace SupportPilot.AgentWorker.Guardrails;

/// <summary>
/// The result of a prompt-injection screen: whether the text was flagged and, if so, by which rule. The rule id is
/// one of the fixed ids of the screen, never derived from the input, so it is safe to log.
/// </summary>
public sealed record ScreenVerdict(bool Flagged, string? RuleId)
{
    public static readonly ScreenVerdict Clean = new(false, null);
}
