using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace SupportPilot.Database;

/// <summary>The <c>migrate</c> command: apply pending migrations and exit, without starting the host.</summary>
public static class MigrationCommand
{
    public const string Name = "migrate";

    private const string LoggerCategory = "SupportPilot.Database.MigrationCommand";

    /// <summary>True only when the arguments are exactly <c>["migrate"]</c>.</summary>
    public static bool IsRequested(string[] args) => args is [Name];

    /// <summary>Applies the migrations. Returns 0 on success and 1 on any failure or timeout; never throws.</summary>
    public static async Task<int> RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ILogger logger = NullLogger.Instance;
        try
        {
            logger = services.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory) ?? NullLogger.Instance;
            var runner = services.GetRequiredService<IMigrationRunner>();
            var options = services.GetRequiredService<IOptions<DatabaseOptions>>().Value;

            var applied = await MigrationTimeout.RunAsync(runner, options.MigrationTimeout, cancellationToken);
            logger.LogInformation("Migrations complete: {Count} applied.", applied.Count);
            return 0;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Database migration failed.");
            return 1;
        }
    }
}
