namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// The chat model the worker answers tickets with (section <c>Model</c>). The API key never goes in
/// an appsettings file: supply it through user secrets or the <c>Model__ApiKey</c> environment variable.
/// </summary>
public sealed class ModelOptions
{
    public const string SectionName = "Model";
    public const int DefaultMaxOutputTokens = 1024;
    public const int MaxAllowedOutputTokens = 8192;

    /// <summary>The model provider. The only supported value is <c>Anthropic</c> (case-insensitive).</summary>
    public string? Provider { get; set; }

    public string? ModelId { get; set; }

    public string? ApiKey { get; set; }

    /// <summary>The output limit for one answer, 1-8192.</summary>
    public int MaxOutputTokens { get; set; } = DefaultMaxOutputTokens;
}
