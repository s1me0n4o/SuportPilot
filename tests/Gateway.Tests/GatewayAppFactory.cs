using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SupportPilot.Database;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Gateway.Tests.Authentication;
using SupportPilot.Marketplace;

namespace SupportPilot.Gateway.Tests;

/// <summary>
/// The Gateway under test, with the migration runner replaced by a fake so no test touches
/// PostgreSQL (the factory runs in Development, where migrations run on startup), and the
/// <see cref="TestApiKeys"/> configured unless <see cref="ConfigureApiKeys"/> is false. Refund execution is off, so
/// no background poller touches PostgreSQL or the marketplace. The ticket outbox relay is off too
/// (<c>Tickets:Outbox:Enabled=false</c>), so endpoint tests never touch PostgreSQL or RabbitMQ in the background.
/// Unless <see cref="UseInMemoryMarketplace"/> is false, the production ledger marketplace (which reads PostgreSQL) is replaced by the in-memory sample
/// (<c>AddSampleMarketplaceWithRefunds</c>), so endpoint tests see the seed without a database.
/// </summary>
public class GatewayAppFactory : WebApplicationFactory<Program>
{
    public FakeMigrationRunner MigrationRunner { get; } = new();

    public bool ConfigureApiKeys { get; init; } = true;

    public bool UseInMemoryMarketplace { get; init; } = true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Refunds:Execution:Enabled", "false");
        builder.UseSetting("Tickets:Outbox:Enabled", "false");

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

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IMigrationRunner>(MigrationRunner);
            if (UseInMemoryMarketplace)
            {
                services.RemoveAll<IMarketplaceReader>();
                services.RemoveAll<IMarketplaceRefundWriter>();
                services.RemoveAll<IRefundLedgerReader>();
                services.AddSampleMarketplaceWithRefunds();
            }
        });
    }
}

public sealed class FakeMigrationRunner : IMigrationRunner
{
    private int _calls;

    public int Calls => _calls;

    public Exception? ExceptionToThrow { get; init; }

    /// <summary>When set, <see cref="ExceptionToThrow"/> is thrown only after this task completes.</summary>
    public Task? ThrowAfter { get; init; }

    public Task<IReadOnlyList<Migration>> MigrateAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        if (ExceptionToThrow is null)
        {
            return Task.FromResult<IReadOnlyList<Migration>>([]);
        }

        return ThrowAfter is null
            ? Task.FromException<IReadOnlyList<Migration>>(ExceptionToThrow)
            : ThrowAfterAsync(ThrowAfter, ExceptionToThrow, cancellationToken);
    }

    private static async Task<IReadOnlyList<Migration>> ThrowAfterAsync(
        Task gate,
        Exception exception,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        throw exception;
    }
}
