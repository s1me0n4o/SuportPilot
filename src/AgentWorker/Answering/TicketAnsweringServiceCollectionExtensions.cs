using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using SupportPilot.AgentWorker.Agent;
using SupportPilot.AgentWorker.Guardrails;
using SupportPilot.AgentWorker.Retrieval;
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
    private const string MarketplaceConnectionStringKey =
        McpServerLaunchOptions.SectionName + ":" + nameof(McpServerLaunchOptions.MarketplaceConnectionString);
    private const string PostgresConnectionStringKey = "ConnectionStrings:" + PostgresConnectionName;
    private const string BaseUrlKey = RetrievalOptions.SectionName + ":" + nameof(RetrievalOptions.BaseUrl);
    private const string ServiceTokenKey = RetrievalOptions.SectionName + ":" + nameof(RetrievalOptions.ServiceToken);
    private const string TopKKey = RetrievalOptions.SectionName + ":" + nameof(RetrievalOptions.TopK);
    private const string MinSimilarityKey = RetrievalOptions.SectionName + ":" + nameof(RetrievalOptions.MinSimilarity);
    private const string RetrievalRequestTimeoutKey = RetrievalOptions.SectionName + ":" + nameof(RetrievalOptions.RequestTimeout);
    private const string HandlerTimeoutKey = TicketConsumerOptions.SectionName + ":" + nameof(TicketConsumerOptions.HandlerTimeout);

    /// <summary>
    /// Registers ticket answering (the agent loop) and makes <see cref="AnsweringTicketHandler"/> the <see cref="ITicketHandler"/>.
    /// Nothing connects or launches here: the connection string is read when the data source is first resolved, the
    /// model client connects on its first request, an McpServer process starts only when a ticket is handled, and the
    /// RAG service is called only when the model searches the policies.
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
            .Validate(
                options => options.Arguments is null || !options.Arguments.Any(SetsConnectionString),
                $"{ArgumentsKey} must not set a connection string.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.MarketplaceConnectionString),
                $"{MarketplaceConnectionStringKey} is required.")
            .Validate(
                options => string.IsNullOrWhiteSpace(options.MarketplaceConnectionString)
                    || TryGetUsername(options.MarketplaceConnectionString, out _),
                $"{MarketplaceConnectionStringKey} must be a valid PostgreSQL connection string.")
            .Validate<IServiceProvider>(
                (options, provider) => IsDevelopment(provider)
                    || !HasTheWorkersUser(options.MarketplaceConnectionString, configuration.GetConnectionString(PostgresConnectionName)),
                $"{MarketplaceConnectionStringKey} must use another database user than {PostgresConnectionStringKey} outside Development.")
            .ValidateOnStart();

        services.AddOptions<RetrievalOptions>()
            .Bind(configuration.GetSection(RetrievalOptions.SectionName))
            .Validate(options => !string.IsNullOrWhiteSpace(options.BaseUrl), $"{BaseUrlKey} is required.")
            .Validate(
                options => string.IsNullOrWhiteSpace(options.BaseUrl) || RetrievalOptions.IsHttpUrl(options.BaseUrl),
                $"{BaseUrlKey} must be an absolute http or https URI.")
            .Validate(
                options => !RetrievalOptions.IsHttpUrl(options.BaseUrl) || RetrievalOptions.IsAllowedBaseUrl(options.BaseUrl),
                $"{BaseUrlKey} must use https unless the host is loopback.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.ServiceToken), $"{ServiceTokenKey} is required.")
            .Validate(
                options => string.IsNullOrWhiteSpace(options.ServiceToken) || options.ServiceToken.Length >= RetrievalOptions.MinServiceTokenLength,
                $"{ServiceTokenKey} must be at least {RetrievalOptions.MinServiceTokenLength} characters.")
            .Validate(
                options => options.TopK is >= RetrievalOptions.MinTopK and <= RetrievalOptions.MaxAllowedTopK,
                $"{TopKKey} must be between {RetrievalOptions.MinTopK} and {RetrievalOptions.MaxAllowedTopK}.")
            .Validate(
                options => options.MinSimilarity is > 0 and <= 1,
                $"{MinSimilarityKey} must be greater than 0 and at most 1.")
            .Validate(options => options.RequestTimeout > TimeSpan.Zero, $"{RetrievalRequestTimeoutKey} must be positive.")
            .Validate<IOptions<TicketConsumerOptions>>(
                (options, consumer) => options.RequestTimeout <= TimeSpan.Zero || options.RequestTimeout < consumer.Value.HandlerTimeout,
                $"{RetrievalRequestTimeoutKey} must be less than {HandlerTimeoutKey}.")
            .ValidateOnStart();

        // The answerer is a singleton and keeps its typed client, so connections are recycled by the primary handler
        // rather than by the factory's handler rotation. RetrievalOptions.RequestTimeout bounds each request.
        services.AddHttpClient<IPolicySearchClient, RagPolicySearchClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        services.AddSingleton<IChatClient>(sp => ChatClientFactory.Create(sp.GetRequiredService<IOptions<ModelOptions>>().Value));
        services.AddSingleton<IMcpServerProcessLauncher, McpServerProcessLauncher>();
        services.AddSingleton<IToolSessionFactory, McpToolSessionFactory>();
        services.AddSingleton<IPromptInjectionScreen, PatternPromptInjectionScreen>();
        services.AddSingleton<AgentTicketAnswerer>();
        services.AddSingleton<ITicketAnswerer>(sp => sp.GetRequiredService<AgentTicketAnswerer>());
        services.AddSingleton<IAgentRunner>(sp => sp.GetRequiredService<AgentTicketAnswerer>());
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

    private static readonly string[] BareConnectionStringPrefixes = ["ConnectionStrings:", "ConnectionStrings__", "ConnectionStrings="];

    // Any form the command-line configuration provider reads as a ConnectionStrings key: --key, /key and the bare
    // key=value form (with ':' or '__' as the separator). A bare argument only counts when the word is followed by a
    // separator, so an ordinary value that merely contains it (a file name, say) is still accepted.
    private static bool SetsConnectionString(string? argument)
    {
        if (argument is null)
        {
            return false;
        }

        var trimmed = argument.TrimStart();
        return trimmed.StartsWith("--ConnectionStrings", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("/ConnectionStrings", StringComparison.OrdinalIgnoreCase)
            || BareConnectionStringPrefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    // Without a host environment (a bare service provider), the strict, non-Development rules apply.
    private static bool IsDevelopment(IServiceProvider provider) =>
        provider.GetService<IHostEnvironment>()?.IsDevelopment() == true;

    /// <summary>
    /// Whether the marketplace connection string logs in as the same database user (compared ordinally) as the worker's
    /// own connection string, so the worker's full-access credential would reach the model-facing process. Unparseable or
    /// missing values are reported by the other rules.
    /// </summary>
    private static bool HasTheWorkersUser(string? marketplace, string? postgres) =>
        !string.IsNullOrWhiteSpace(marketplace)
        && !string.IsNullOrWhiteSpace(postgres)
        && TryGetUsername(marketplace, out var marketplaceUser)
        && TryGetUsername(postgres, out var postgresUser)
        && string.Equals(marketplaceUser, postgresUser, StringComparison.Ordinal);

    // The parser's message can quote the value, so it is dropped.
    private static bool TryGetUsername(string connectionString, out string? username)
    {
        try
        {
            username = new NpgsqlConnectionStringBuilder(connectionString).Username;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            username = null;
            return false;
        }
    }

    private static readonly string[] BareTicketContextPrefixes = ["Ticket:", "Ticket__", "Ticket="];

    private static readonly string[] TicketContextSwitches = ["--Ticket", "/Ticket"];

    // Any form the command-line configuration provider reads as a Ticket key: --key or /key (followed by ':', '__', '='
    // or nothing, when the value is the next argument) and the bare key=value form (with ':' or '__' as the separator).
    // A bare argument only counts when the word is followed by a separator, so an ordinary value that merely starts with
    // it (Tickets.json, say) is still accepted.
    private static bool SetsTicketContext(string? argument)
    {
        if (argument is null)
        {
            return false;
        }

        var trimmed = argument.TrimStart();
        return TicketContextSwitches.Any(prefix => IsTicketSwitch(trimmed, prefix))
            || BareTicketContextPrefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTicketSwitch(string trimmed, string prefix) =>
        trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && (trimmed.Length == prefix.Length || trimmed[prefix.Length] is ':' or '_' or '=');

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
