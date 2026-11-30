using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace SupportPilot.Database.Tests;

public class DatabaseServiceCollectionExtensionsTests
{
    // Port 1 on loopback: nothing listens there, so any connection attempt would fail the test.
    private const string UnreachablePostgres = "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Options_Defaults()
    {
        using var provider = BuildProvider([]);

        var options = provider.GetRequiredService<IOptions<DatabaseOptions>>().Value;

        Assert.False(options.MigrateOnStartup);
        Assert.Equal(TimeSpan.FromMinutes(1), options.MigrationTimeout);
        Assert.Equal("Database", DatabaseOptions.SectionName);
    }

    [Fact]
    public void Options_BindFromConfiguration()
    {
        using var provider = BuildProvider(new()
        {
            ["Database:MigrateOnStartup"] = "true",
            ["Database:MigrationTimeout"] = "00:00:30",
        });

        var options = provider.GetRequiredService<IOptions<DatabaseOptions>>().Value;

        Assert.True(options.MigrateOnStartup);
        Assert.Equal(TimeSpan.FromSeconds(30), options.MigrationTimeout);
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    public async Task NonPositiveMigrationTimeout_FailsHostStart(string timeout)
    {
        var runner = new FakeMigrationRunner();
        using var host = BuildHost(new() { ["Database:MigrateOnStartup"] = "true", ["Database:MigrationTimeout"] = timeout }, runner);

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Ct));

        Assert.Contains("Database:MigrationTimeout", exception.Message);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task Registers_RunnerAndStartupService_WithoutConnecting()
    {
        // Startup migrations off: building, resolving and starting the host must not open a connection.
        using var host = BuildHost(new() { ["ConnectionStrings:Postgres"] = UnreachablePostgres }, runner: null);

        Assert.IsType<PostgresMigrationRunner>(host.Services.GetRequiredService<IMigrationRunner>());
        Assert.Contains(host.Services.GetServices<IHostedService>(), service => service is MigrateOnStartupService);

        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    private static ServiceProvider BuildProvider(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDatabaseMigrations(configuration);
        return services.BuildServiceProvider();
    }

    private static IHost BuildHost(Dictionary<string, string?> settings, FakeMigrationRunner? runner)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(sp => NpgsqlDataSource.Create(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("Postgres") ?? UnreachablePostgres));
        builder.Services.AddDatabaseMigrations(builder.Configuration);
        if (runner is not null)
        {
            builder.Services.AddSingleton<IMigrationRunner>(runner);
        }

        return builder.Build();
    }
}
