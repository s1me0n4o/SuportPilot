using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SupportPilot.Database;

namespace SupportPilot.Gateway.Tests;

/// <summary>
/// The Gateway under test, with the migration runner replaced by a fake so no test touches
/// PostgreSQL (the factory runs in Development, where migrations run on startup).
/// </summary>
public class GatewayAppFactory : WebApplicationFactory<Program>
{
    public FakeMigrationRunner MigrationRunner { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services => services.AddSingleton<IMigrationRunner>(MigrationRunner));
    }
}

public sealed class FakeMigrationRunner : IMigrationRunner
{
    private int _calls;

    public int Calls => _calls;

    public Exception? ExceptionToThrow { get; init; }

    public Task<IReadOnlyList<Migration>> MigrateAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return ExceptionToThrow is null
            ? Task.FromResult<IReadOnlyList<Migration>>([])
            : Task.FromException<IReadOnlyList<Migration>>(ExceptionToThrow);
    }
}
