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
    public const int DefaultMaxRetries = 0;
    public const int MaxAllowedRetries = 3;
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(45);

    /// <summary>The model provider. The only supported value is <c>Anthropic</c> (case-insensitive).</summary>
    public string? Provider { get; set; }

    public string? ModelId { get; set; }

    public string? ApiKey { get; set; }

    /// <summary>The output limit for one answer, 1-8192.</summary>
    public int MaxOutputTokens { get; set; } = DefaultMaxOutputTokens;

    /// <summary>
    /// Retries inside the model SDK, 0-3. Defaults to 0 so the ticket queue's retry and dead-letter
    /// path is the only retry and each queue attempt makes at most one paid call.
    /// </summary>
    public int MaxRetries { get; set; } = DefaultMaxRetries;

    /// <summary>
    /// The timeout for one model request. Must be positive and below <c>TicketConsumer:HandlerTimeout</c>,
    /// so a slow request fails as a normal handler error and goes through the queue's retry path.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = DefaultRequestTimeout;
}
