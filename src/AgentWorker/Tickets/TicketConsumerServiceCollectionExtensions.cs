using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Answering;

namespace SupportPilot.AgentWorker.Tickets;

public static class TicketConsumerServiceCollectionExtensions
{
    private const string RetryDelaysKey = TicketConsumerOptions.SectionName + ":" + nameof(TicketConsumerOptions.RetryDelays);

    /// <summary>
    /// Registers the ticket consumer. Nothing connects here: the connection string is read and the
    /// connection opened only when the hosted consumer starts. The handler is
    /// <see cref="AnsweringTicketHandler"/>, whose dependencies come from <c>AddTicketAnswering</c>.
    /// </summary>
    public static IServiceCollection AddTicketConsumer(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<TicketConsumerOptions>()
            .Bind(configuration.GetSection(TicketConsumerOptions.SectionName))
            .Validate(
                options => options.EffectiveRetryDelays.All(delay => delay > TimeSpan.Zero && delay <= TicketConsumerOptions.MaxRetryDelay),
                $"{RetryDelaysKey}: every delay must be greater than 0 and at most 24 hours.")
            .Validate(
                options => options.EffectiveRetryDelays.Count <= TicketConsumerOptions.MaxRetryDelays,
                $"{RetryDelaysKey}: at most {TicketConsumerOptions.MaxRetryDelays} delays are allowed.")
            .Validate(
                options => options.HandlerTimeout > TimeSpan.Zero,
                $"{TicketConsumerOptions.SectionName}:{nameof(TicketConsumerOptions.HandlerTimeout)} must be positive.")
            .Validate(
                options => options.PublishTimeout > TimeSpan.Zero,
                $"{TicketConsumerOptions.SectionName}:{nameof(TicketConsumerOptions.PublishTimeout)} must be positive.")
            .Validate(
                options => options.ReconnectDelay > TimeSpan.Zero,
                $"{TicketConsumerOptions.SectionName}:{nameof(TicketConsumerOptions.ReconnectDelay)} must be positive.")
            .ValidateOnStart();

        services.AddSingleton<ITicketHandler, AnsweringTicketHandler>();
        services.AddSingleton(sp => TicketTopology.Default(sp.GetRequiredService<IOptions<TicketConsumerOptions>>().Value));
        services.AddSingleton<TicketDeliveryHandler>();
        services.AddSingleton<IRabbitMqConnector, RabbitMqConnector>();
        services.AddHostedService<RabbitMqTicketConsumer>();

        return services;
    }
}
