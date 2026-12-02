namespace SupportPilot.AgentWorker.Guardrails;

/// <summary>A deterministic prompt-injection screen for one piece of text.</summary>
public interface IPromptInjectionScreen
{
    /// <summary>Screens <paramref name="text"/>. An empty text is clean; a null text throws <see cref="ArgumentNullException"/>.</summary>
    ScreenVerdict Screen(string text);
}
