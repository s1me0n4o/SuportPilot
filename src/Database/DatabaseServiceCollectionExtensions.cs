using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace SupportPilot.Database;

public static class DatabaseServiceCollectionExtensions
{
    /// <summary>
    /// Registers the migration runner (over the host's <see cref="NpgsqlDataSource"/>, which the host
    /// must register) and the startup service. Nothing connects here.
    /// </summary>
    public static IServiceCollection AddDatabaseMigrations(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection(DatabaseOptions.SectionName))
            .Validate(options => options.MigrationTimeout > TimeSpan.Zero, $"{MigrationTimeout.SettingName} must be positive.")
            .ValidateOnStart();

        services.AddSingleton<IMigrationRunner>(sp => new PostgresMigrationRunner(
            sp.GetRequiredService<NpgsqlDataSource>(),
            MigrationCatalog.Embedded,
            sp.GetRequiredService<ILogger<PostgresMigrationRunner>>()));
        services.AddHostedService<MigrateOnStartupService>();

        return services;
    }
}
