using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using SupportPilot.AgentWorker.Agent;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Answering;

public static class TicketAnsweringServiceCollectionExtensions
{
    public const string PostgresConnectionName = "Postgres";

    private const string ProviderKey = ModelOptions.SectionName + ":" + nameof(ModelOptions.Provider);
    private const string ModelIdKey = ModelOptions.SectionName + ":" + nameof(ModelOptions.ModelId);
    private const string ApiKeyKey = ModelOptions.SectionName + ":" + nameof(ModelOptions.ApiKey);
    private const string MaxOutputTokensKey = ModelOptions.SectionName + ":" + nameof(ModelOptions.MaxOutputTokens);
    private const string MaxRetriesKey = ModelOptions.SectionName + ":" + nameof(ModelOptions.MaxRetries);
    private const string RequestTimeoutKey = ModelOptions.SectionName + ":" + nameof(ModelOptions.RequestTimeout);
    private const string MaxStepsKey = AgentOptions.SectionName + ":" + nameof(AgentOptions.MaxSteps);
    private const string MaxToolCallsKey = AgentOptions.SectionName + ":" + nameof(AgentOptions.MaxToolCalls);
    private const string MaxTokensPerTicketKey = AgentOptions.SectionName + ":" + nameof(AgentOptions.MaxTokensPerTicket);
    private const string ToolCallTimeoutKey = AgentOptions.SectionName + ":" + nameof(AgentOptions.ToolCallTimeout);
    private const string McpStartupTimeoutKey = AgentOptions.SectionName + ":" + nameof(AgentOptions.McpStartupTimeout);
    private const string CommandKey = McpServerLaunchOptions.SectionName + ":" + nameof(McpServerLaunchOptions.Command);
    private const string ArgumentsKey = McpServerLaunchOptions.SectionName + ":" + nameof(McpServerLaunchOptions.Arguments);
    private const string HandlerTimeoutKey = TicketConsumerOptions.SectionName + ":" + nameof(TicketConsumerOptions.HandlerTimeout);

    /// <summary>
    /// Registers ticket answering (the agent loop) and makes <see cref="AnsweringTicketHandler"/> the <see cref="ITicketHandler"/>.
    /// Nothing connects or launches here: the connection string is read when the data source is first resolved, the
    /// model client connects on its first request, and an McpServer process starts only when a ticket is handled.
    /// Validation messages name keys, never values.
    /// </summary>
    public static IServiceCollection AddTicketAnswering(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ModelOptions>()
            .Bind(configuration.GetSection(ModelOptions.SectionName))
            .Validate(options => !string.IsNullOrWhiteSpace(options.Provider), $"{ProviderKey} is required.")
            .Validate(
                options => string.IsNullOrWhiteSpace(options.Provider) || ChatClientFactory.IsSupported(options.Provider),
                $"{ProviderKey} must be '{ChatClientFactory.AnthropicProvider}'.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.ModelId), $"{ModelIdKey} is required.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.ApiKey), $"{ApiKeyKey} is required.")
            .Validate(
                options => options.MaxOutputTokens is >= 1 and <= ModelOptions.MaxAllowedOutputTokens,
                $"{MaxOutputTokensKey} must be between 1 and {ModelOptions.MaxAllowedOutputTokens}.")
            .Validate(
                options => options.MaxRetries is >= 0 and <= ModelOptions.MaxAllowedRetries,
                $"{MaxRetriesKey} must be between 0 and {ModelOptions.MaxAllowedRetries}.")
            .Validate(options => options.RequestTimeout > TimeSpan.Zero, $"{RequestTimeoutKey} must be positive.")
            .Validate<IOptions<TicketConsumerOptions>>(
                (options, consumer) => options.RequestTimeout <= TimeSpan.Zero || options.RequestTimeout < consumer.Value.HandlerTimeout,
                $"{RequestTimeoutKey} must be less than {HandlerTimeoutKey}.")
            .ValidateOnStart();

        services.AddOptions<AgentOptions>()
            .Bind(configuration.GetSection(AgentOptions.SectionName))
            .Validate(
                options => options.MaxSteps is >= AgentOptions.MinSteps and <= AgentOptions.MaxAllowedSteps,
                $"{MaxStepsKey} must be between {AgentOptions.MinSteps} and {AgentOptions.MaxAllowedSteps}.")
            .Validate(
                options => options.MaxToolCalls is >= 0 and <= AgentOptions.MaxAllowedToolCalls,
                $"{MaxToolCallsKey} must be between 0 and {AgentOptions.MaxAllowedToolCalls}.")
            .Validate(
                options => options.MaxTokensPerTicket is >= AgentOptions.MinTokensPerTicket and <= AgentOptions.MaxAllowedTokensPerTicket,
                $"{MaxTokensPerTicketKey} must be between {AgentOptions.MinTokensPerTicket} and {AgentOptions.MaxAllowedTokensPerTicket}.")
            .Validate(options => options.ToolCallTimeout > TimeSpan.Zero, $"{ToolCallTimeoutKey} must be positive.")
            .Validate<IOptions<TicketConsumerOptions>>(
                (options, consumer) => options.ToolCallTimeout <= TimeSpan.Zero || options.ToolCallTimeout < consumer.Value.HandlerTimeout,
                $"{ToolCallTimeoutKey} must be less than {HandlerTimeoutKey}.")
            .Validate(options => options.McpStartupTimeout > TimeSpan.Zero, $"{McpStartupTimeoutKey} must be positive.")
            .Validate<IOptions<TicketConsumerOptions>>(
                (options, consumer) => options.McpStartupTimeout <= TimeSpan.Zero || options.McpStartupTimeout < consumer.Value.HandlerTimeout,
                $"{McpStartupTimeoutKey} must be less than {HandlerTimeoutKey}.")
            .ValidateOnStart();

        services.AddOptions<McpServerLaunchOptions>()
            .Bind(configuration.GetSection(McpServerLaunchOptions.SectionName))
            .Validate(options => !string.IsNullOrWhiteSpace(options.Command), $"{CommandKey} is required.")
            .Validate(
                options => string.IsNullOrWhiteSpace(options.Command) || !IsShell(options.Command),
                $"{CommandKey} must not be a shell.")
            .Validate(
                options => options.Arguments is null || !options.Arguments.Any(SetsTicketContext),
                $"{ArgumentsKey} must not set the ticket context.")
            .ValidateOnStart();

        services.AddSingleton<IChatClient>(sp => ChatClientFactory.Create(sp.GetRequiredService<IOptions<ModelOptions>>().Value));
        services.AddSingleton<IMcpServerProcessLauncher, McpServerProcessLauncher>();
        services.AddSingleton<IToolSessionFactory, McpToolSessionFactory>();
        services.AddSingleton<ITicketAnswerer, AgentTicketAnswerer>();
        services.AddSingleton(sp => NpgsqlDataSource.Create(GetRequiredConnectionString(
            sp.GetRequiredService<IConfiguration>(), PostgresConnectionName)));
        services.AddSingleton<ITicketAnswerStore, PostgresTicketAnswerStore>();
        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Singleton<ITicketHandler, AnsweringTicketHandler>());

        return services;
    }

    private static readonly string[] Shells = ["cmd", "powershell", "pwsh", "sh", "bash", "zsh"];

    private static bool IsShell(string command)
    {
        // Both separators, so a Windows path is recognized on any OS.
        var fileName = Path.GetFileNameWithoutExtension(command.Trim().Replace('\\', '/'));
        return Shells.Contains(fileName, StringComparer.OrdinalIgnoreCase);
    }

    private static bool SetsTicketContext(string? argument) =>
        argument is not null
        && (argument.TrimStart().StartsWith("--Ticket:", StringComparison.OrdinalIgnoreCase)
            || argument.TrimStart().StartsWith("/Ticket:", StringComparison.OrdinalIgnoreCase));

    private static string GetRequiredConnectionString(IConfiguration configuration, string name)
    {
        var value = configuration.GetConnectionString(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"The connection string 'ConnectionStrings:{name}' is not configured.");
        }

        return value;
    }
}
