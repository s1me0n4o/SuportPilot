using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace SupportPilot.Database;

/// <summary>
/// Applies migrations in <see cref="StartingAsync"/>, which the host runs before any hosted
/// service's <c>StartAsync</c> (including the web server's), when <c>Database:MigrateOnStartup</c>
/// is true. A failure or timeout propagates, so the host does not start without its schema.
/// </summary>
public sealed class MigrateOnStartupService : IHostedLifecycleService
{
    private readonly IMigrationRunner _runner;
    private readonly IOptions<DatabaseOptions> _options;

    public MigrateOnStartupService(IMigrationRunner runner, IOptions<DatabaseOptions> options)
    {
        _runner = runner;
        _options = options;
    }

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var options = _options.Value;
        if (!options.MigrateOnStartup)
        {
            return;
        }

        await MigrationTimeout.RunAsync(_runner, options.MigrationTimeout, cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
