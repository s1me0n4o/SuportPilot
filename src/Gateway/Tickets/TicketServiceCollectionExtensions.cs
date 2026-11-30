using Npgsql;

namespace SupportPilot.Gateway.Tickets;

public static class TicketServiceCollectionExtensions
{
    public const string PostgresConnectionName = "Postgres";
    public const string RabbitMqConnectionName = "RabbitMq";

    /// <summary>
    /// Registers the ticket services. Nothing connects here: connection strings are read and
    /// connections opened only when a ticket is submitted.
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

        return services;
    }
}
