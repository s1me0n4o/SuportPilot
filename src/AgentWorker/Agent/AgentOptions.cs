namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// The per-ticket limits and timeouts of the agent loop (section <c>Agent</c>). A ticket that reaches a limit gets
/// the fixed hand-off answer instead of being retried, so a runaway ticket costs at most one loop.
/// </summary>
public sealed class AgentOptions
{
    public const string SectionName = "Agent";
    public const int DefaultMaxSteps = 6;
    public const int MinSteps = 1;
    public const int MaxAllowedSteps = 20;
    public const int DefaultMaxToolCalls = 8;
    public const int MaxAllowedToolCalls = 50;
    public const int DefaultMaxTokensPerTicket = 40000;
    public const int MinTokensPerTicket = 1000;
    public const int MaxAllowedTokensPerTicket = 1000000;
    public static readonly TimeSpan DefaultToolCallTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultMcpStartupTimeout = TimeSpan.FromSeconds(20);

    /// <summary>The most model calls for one ticket, 1-20.</summary>
    public int MaxSteps { get; set; } = DefaultMaxSteps;

    /// <summary>The most tool calls the model may request for one ticket, 0-50, rejected ones included.</summary>
    public int MaxToolCalls { get; set; } = DefaultMaxToolCalls;

    /// <summary>The input plus output tokens of all model calls for one ticket, 1000-1000000.</summary>
    public int MaxTokensPerTicket { get; set; } = DefaultMaxTokensPerTicket;

    /// <summary>The limit for one tool call. Must be positive and below <c>TicketConsumer:HandlerTimeout</c>.</summary>
    public TimeSpan ToolCallTimeout { get; set; } = DefaultToolCallTimeout;

    /// <summary>
    /// The limit for starting the McpServer process, the MCP initialize handshake and <c>tools/list</c>.
    /// Must be positive and below <c>TicketConsumer:HandlerTimeout</c>.
    /// </summary>
    public TimeSpan McpStartupTimeout { get; set; } = DefaultMcpStartupTimeout;
}
