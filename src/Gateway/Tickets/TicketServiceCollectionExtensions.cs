using Npgsql;
using SupportPilot.Gateway.Tickets.Outbox;

namespace SupportPilot.Gateway.Tickets;

public static class TicketServiceCollectionExtensions
{
    public const string PostgresConnectionName = "Postgres";
    public const string RabbitMqConnectionName = "RabbitMq";

    /// <summary>
    /// Registers the ticket services. Nothing connects here: connection strings are read and
    /// connections opened only when a ticket is submitted or the outbox relay polls. The
    /// <see cref="TicketOutboxRelayService"/> is registered only when <c>Tickets:Outbox:Enabled</c> is true (the
    /// default; read once, here).
    /// </summary>
    public static IServiceCollection AddTickets(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddOptions<TicketOptions>()
            .Bind(configuration.GetSection(TicketOptions.SectionName))
            .Validate(options => options.DependencyTimeout > TimeSpan.Zero, "Tickets:DependencyTimeout must be positive.")
            .Validate(options => options.MaxRequestBodySize > 0, "Tickets:MaxRequestBodySize must be positive.")
            .ValidateOnStart();

        services.AddSingleton(sp => NpgsqlDataSource.Create(
            sp.GetRequiredService<IConfiguration>().GetRequiredConnectionString(PostgresConnectionName)));
        services.AddSingleton<ITicketStore, PostgresTicketStore>();
        services.AddSingleton<ITicketPublisher>(sp => new RabbitMqTicketPublisher(
            sp.GetRequiredService<IConfiguration>().GetRequiredConnectionString(RabbitMqConnectionName)));

        services.AddOptions<TicketOutboxOptions>()
            .Bind(configuration.GetSection(TicketOutboxOptions.SectionName))
            .Validate(
                options => options.PollInterval >= TicketOutboxOptions.MinPollInterval && options.PollInterval <= TicketOutboxOptions.MaxPollInterval,
                "Tickets:Outbox:PollInterval must be between 1 second and 1 hour.")
            .Validate(
                options => options.BatchSize is >= 1 and <= TicketOutboxOptions.MaxBatchSize,
                "Tickets:Outbox:BatchSize must be between 1 and 500.")
            .ValidateOnStart();
        services.AddSingleton<ITicketOutboxStore, PostgresTicketOutboxStore>();
        if (TicketOutboxRelayService.IsEnabled(configuration))
        {
            services.AddHostedService<TicketOutboxRelayService>();
        }

        return services;
    }
}
