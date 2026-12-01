using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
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
    private const string HandlerTimeoutKey = TicketConsumerOptions.SectionName + ":" + nameof(TicketConsumerOptions.HandlerTimeout);

    /// <summary>
    /// Registers ticket answering and makes <see cref="AnsweringTicketHandler"/> the <see cref="ITicketHandler"/>.
    /// Nothing connects here: the connection string is read when the data source is first resolved, and
    /// the model client connects on its first request. Validation messages name keys, never values.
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

        services.AddSingleton<IChatClient>(sp => ChatClientFactory.Create(sp.GetRequiredService<IOptions<ModelOptions>>().Value));
        services.AddSingleton<ITicketAnswerer, ChatTicketAnswerer>();
        services.AddSingleton(sp => NpgsqlDataSource.Create(GetRequiredConnectionString(
            sp.GetRequiredService<IConfiguration>(), PostgresConnectionName)));
        services.AddSingleton<ITicketAnswerStore, PostgresTicketAnswerStore>();
        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Singleton<ITicketHandler, AnsweringTicketHandler>());

        return services;
    }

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
