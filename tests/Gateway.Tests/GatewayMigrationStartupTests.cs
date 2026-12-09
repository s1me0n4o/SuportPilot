using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SupportPilot.Database;

namespace SupportPilot.Gateway.Tests;

public class GatewayMigrationStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Development_EnablesMigrateOnStartup()
    {
        using var factory = new GatewayAppFactory();

        var options = factory.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value;

        Assert.True(options.MigrateOnStartup);
        Assert.Equal(TimeSpan.FromMinutes(1), options.MigrationTimeout);
    }

    [Fact]
    public void BaseSettings_DisableMigrateOnStartup()
    {
        using var factory = new GatewayAppFactory().WithWebHostBuilder(builder => builder.UseEnvironment("Production"));

        var options = factory.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value;

        Assert.False(options.MigrateOnStartup);
        Assert.Equal(TimeSpan.FromMinutes(1), options.MigrationTimeout);
    }

    [Fact]
    public void Production_DoesNotRunMigrations()
    {
        using var factory = new GatewayAppFactory();
        using var production = factory.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));

        using var client = production.CreateClient();

        Assert.Equal(0, factory.MigrationRunner.Calls);
    }

    [Fact]
    public void Gateway_RegistersPostgresRunnerAndStartupService()
    {
        // A plain factory (no fake runner): resolving the runner must not connect. Refund execution is off too, or its
        // poller would take the real refund executor lease while the opt-in lease tests run, and so is the ticket outbox
        // relay, or it would publish the dev database's unpublished tickets.
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Database:MigrateOnStartup", "false")
            .UseSetting("Refunds:Execution:Enabled", "false")
            .UseSetting("Tickets:Outbox:Enabled", "false"));

        Assert.IsType<PostgresMigrationRunner>(factory.Services.GetRequiredService<IMigrationRunner>());
        Assert.Contains(
            factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(),
            service => service is MigrateOnStartupService);
    }

    [Fact]
    public async Task MigrateOnStartup_RunsRunnerOnceBeforeServing()
    {
        using var factory = new GatewayAppFactory();

        using var client = factory.CreateClient();
        using var response = await client.GetAsync(HealthEndpoints.Path, Ct);

        Assert.Equal(1, factory.MigrationRunner.Calls);
        Assert.True(response.IsSuccessStatusCode);
    }

    [Fact]
    public void RunnerThrows_ClientCreationFails()
    {
        var failure = new InvalidOperationException("migration failed");
        var runner = new FakeMigrationRunner { ExceptionToThrow = failure };
        using var factory = new GatewayAppFactory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IMigrationRunner>(runner)));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Same(failure, Unwrap(exception));
        Assert.Equal(1, runner.Calls);
    }

    private static Exception Unwrap(Exception exception) =>
        exception is AggregateException { InnerExceptions.Count: 1 } aggregate ? Unwrap(aggregate.InnerExceptions[0]) : exception;
}
