using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Gateway.Refunds.Execution;
using SupportPilot.Gateway.Tests.Tickets;
using SupportPilot.Marketplace;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds.Execution;

public class RefundExecutionServiceTests : IClassFixture<GatewayAppFactory>
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private readonly GatewayAppFactory _factory;

    public RefundExecutionServiceTests(GatewayAppFactory factory)
    {
        _factory = factory;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Poll_ExecutesEachListedRequestWithBatchSize()
    {
        var first = Approved();
        var second = Approved("globex");
        var store = new FakeRefundExecutionStore().Add(first).Add(second);
        var executor = new FakeExecutor();

        await RunUntilAsync(store, executor, () => executor.Calls.Count >= 2, batchSize: 7);

        Assert.Equal([(first.Id, "acme"), (second.Id, "globex")], executor.Calls.Take(2).ToArray());
        Assert.All(store.ListCalls, limit => Assert.Equal(7, limit));
    }

    [Fact]
    public async Task Poll_OneRequestFails_BatchContinues()
    {
        var failing = Approved();
        var timingOut = Approved();
        var next = Approved();
        var store = new FakeRefundExecutionStore().Add(failing).Add(timingOut).Add(next);
        var executor = new FakeExecutor
        {
            Failures =
            {
                [failing.Id] = new InvalidOperationException("secret-detail"),
                [timingOut.Id] = new TimeoutException(),
            },
        };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(store, executor, () => executor.Calls.Any(call => call.Id == next.Id), logs: logs);

        Assert.Equal([failing.Id, timingOut.Id, next.Id], executor.Calls.Take(3).Select(call => call.Id).ToArray());
        Assert.Contains($"Refund request {failing.Id} for tenant acme failed (System.InvalidOperationException)", logs.AllText);
        Assert.Contains($"Refund request {timingOut.Id} for tenant acme failed (System.TimeoutException)", logs.AllText);
        Assert.DoesNotContain("secret-detail", logs.AllText);
    }

    [Fact]
    public async Task Poll_ListFails_NextPollStillRuns()
    {
        var request = Approved();
        var store = new FakeRefundExecutionStore().Add(request);
        store.ListFailures.Enqueue(new InvalidOperationException("secret-detail"));
        var executor = new FakeExecutor();
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(store, executor, () => !executor.Calls.IsEmpty, logs: logs);

        Assert.True(store.ListCalls.Count >= 2);
        Assert.Equal(request.Id, executor.Calls.First().Id);
        Assert.Contains("Approved refund requests could not be listed (System.InvalidOperationException)", logs.AllText);
        Assert.DoesNotContain("secret-detail", logs.AllText);
    }

    [Fact]
    public async Task Poll_EmptyList_KeepsPolling()
    {
        var store = new FakeRefundExecutionStore();
        var executor = new FakeExecutor();

        await RunUntilAsync(store, executor, () => store.ListCalls.Count >= 3);

        Assert.Empty(executor.Calls);
    }

    [Fact]
    public async Task Stop_WhileExecuting_CancelsCleanly()
    {
        var store = new FakeRefundExecutionStore().Add(Approved());
        var executor = new FakeExecutor { WaitUntilCancelled = true };
        using var service = Service(store, executor);

        await service.StartAsync(Ct);
        await WaitUntilAsync(() => !executor.Calls.IsEmpty);
        var stopped = service.StopAsync(Ct);

        await stopped.WaitAsync(WaitLimit, Ct);
        Assert.True(executor.ObservedCancellation);
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Poll_WithRealExecutor_ExecutesApprovedRequest()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var request = Approved();
        var store = new FakeRefundExecutionStore().Add(request);
        var options = Options(TimeSpan.FromMilliseconds(20), 20);
        var executor = new RefundExecutor(
            store, marketplace, TimeProvider.System, options, LoggerFactory.Create(_ => { }).CreateLogger<RefundExecutor>());

        await RunUntilAsync(store, executor, () => !store.Records.IsEmpty);

        Assert.Equal(RefundRequestStatus.Executed, store.StatusOf(request.Id));
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
    }

    [Fact]
    public void Gateway_ExecutionDisabled_RegistersNoService()
    {
        // GatewayAppFactory sets Refunds:Execution:Enabled=false over the Development setting.
        Assert.DoesNotContain(_factory.Services.GetServices<IHostedService>(), service => service is RefundExecutionService);
        Assert.False(_factory.Services.GetRequiredService<IOptions<RefundOptions>>().Value.Execution.Enabled);

        // The executor and its dependencies are still registered and resolvable.
        Assert.IsType<RefundExecutor>(_factory.Services.GetRequiredService<IRefundExecutor>());
        Assert.IsType<PostgresRefundExecutionStore>(_factory.Services.GetRequiredService<IRefundExecutionStore>());
        Assert.Same(
            _factory.Services.GetRequiredService<IMarketplaceReader>(),
            _factory.Services.GetRequiredService<IMarketplaceRefundWriter>());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void AddRefundExecution_RegistersServiceOnlyWhenEnabled(string? enabled, bool registered)
    {
        var settings = new Dictionary<string, string?>();
        if (enabled is not null)
        {
            settings["Refunds:Execution:Enabled"] = enabled;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();

        services.AddRefundExecution(configuration);

        Assert.Equal(
            registered,
            services.Any(service => service.ServiceType == typeof(IHostedService) && service.ImplementationType == typeof(RefundExecutionService)));
        Assert.Contains(services, service => service.ServiceType == typeof(IRefundExecutor));
        Assert.Contains(services, service => service.ServiceType == typeof(IRefundExecutionStore));
    }

    [Fact]
    public void DevelopmentSettings_EnableExecution()
    {
        var file = Path.Combine(FindRepoRoot(), "src", "Gateway", "appsettings.Development.json");
        var configuration = new ConfigurationBuilder().AddJsonFile(file, optional: false).Build();

        Assert.True(RefundExecutionServiceCollectionExtensions.IsEnabled(configuration));
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SupportPilot.sln")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException($"No directory from '{AppContext.BaseDirectory}' upwards contains SupportPilot.sln.");
    }

    private static ApprovedRefund Approved(string tenantId = "acme") =>
        new(Guid.CreateVersion7(), tenantId, Guid.CreateVersion7(), "usr-1001", "ord-1001", ["pay-1001"], 450.00m, "USD");

    private static IOptions<RefundOptions> Options(TimeSpan pollInterval, int batchSize)
    {
        var options = new RefundOptions();
        options.Execution.PollInterval = pollInterval;
        options.Execution.BatchSize = batchSize;
        return Microsoft.Extensions.Options.Options.Create(options);
    }

    private static RefundExecutionService Service(
        IRefundExecutionStore store, IRefundExecutor executor, int batchSize = 20, CapturingLoggerProvider? logs = null)
    {
        var loggerFactory = LoggerFactory.Create(builder =>
        {
            if (logs is not null)
            {
                builder.AddProvider(logs);
            }
        });
        return new RefundExecutionService(
            store, executor, TimeProvider.System, Options(TimeSpan.FromMilliseconds(20), batchSize),
            loggerFactory.CreateLogger<RefundExecutionService>());
    }

    private static async Task RunUntilAsync(
        IRefundExecutionStore store,
        IRefundExecutor executor,
        Func<bool> condition,
        int batchSize = 20,
        CapturingLoggerProvider? logs = null)
    {
        using var service = Service(store, executor, batchSize, logs);
        await service.StartAsync(Ct);
        try
        {
            await WaitUntilAsync(condition);
        }
        finally
        {
            await service.StopAsync(Ct);
        }

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>Records each call; throws the configured exception for an id, or waits until cancelled.</summary>
    private sealed class FakeExecutor : IRefundExecutor
    {
        public ConcurrentQueue<(Guid Id, string TenantId)> Calls { get; } = new();

        public Dictionary<Guid, Exception> Failures { get; } = new();

        public bool WaitUntilCancelled { get; init; }

        public bool ObservedCancellation { get; private set; }

        public async Task<RefundExecutionStoreResult> ExecuteAsync(Guid id, string tenantId, CancellationToken cancellationToken)
        {
            Calls.Enqueue((id, tenantId));
            if (WaitUntilCancelled)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    ObservedCancellation = cancellationToken.IsCancellationRequested;
                    throw;
                }
            }

            if (Failures.TryGetValue(id, out var failure))
            {
                throw failure;
            }

            return new RefundExecutionStoreResult.Skipped();
        }
    }
}
