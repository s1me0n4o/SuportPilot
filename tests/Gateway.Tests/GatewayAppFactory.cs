using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SupportPilot.Database;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Gateway.Tests.Authentication;

namespace SupportPilot.Gateway.Tests;

/// <summary>
/// The Gateway under test, with the migration runner replaced by a fake so no test touches
/// PostgreSQL (the factory runs in Development, where migrations run on startup), and the
/// <see cref="TestApiKeys"/> configured unless <see cref="ConfigureApiKeys"/> is false. Refund execution is off, so
/// no background poller touches PostgreSQL or the marketplace.
/// </summary>
public class GatewayAppFactory : WebApplicationFactory<Program>
{
    public FakeMigrationRunner MigrationRunner { get; } = new();

    public bool ConfigureApiKeys { get; init; } = true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Refunds:Execution:Enabled", "false");

        if (ConfigureApiKeys)
        {
            for (var i = 0; i < TestApiKeys.Entries.Count; i++)
            {
                var entry = TestApiKeys.Entries[i];
                var prefix = $"{ApiKeyOptions.SectionName}:Keys:{i}:";
                builder.UseSetting(prefix + nameof(ApiKeyEntry.Name), entry.Name);
                builder.UseSetting(prefix + nameof(ApiKeyEntry.TenantId), entry.TenantId);
                builder.UseSetting(prefix + nameof(ApiKeyEntry.Sha256), entry.Sha256);
                builder.UseSetting(prefix + nameof(ApiKeyEntry.Role), entry.Role.ToString());
                if (entry.Approver is not null)
                {
                    builder.UseSetting(prefix + nameof(ApiKeyEntry.Approver), entry.Approver);
                }
            }
        }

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
