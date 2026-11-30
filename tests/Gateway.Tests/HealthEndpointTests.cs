using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace SupportPilot.Gateway.Tests;

public class HealthEndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string SecretDetail = "secret-detail";

    private readonly WebApplicationFactory<Program> _factory;

    public HealthEndpointTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Get_Health_ReturnsHealthy200()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(HealthEndpoints.Path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Get_Health_WhenCheckUnhealthy_Returns503WithoutDetails()
    {
        using var client = CreateClientWithCheck(() => HealthCheckResult.Unhealthy(SecretDetail));

        using var response = await client.GetAsync(HealthEndpoints.Path, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", body);
        Assert.DoesNotContain(SecretDetail, body);
        Assert.DoesNotContain("failing", body);
    }

    [Fact]
    public async Task Get_Health_WhenCheckThrows_Returns503WithoutExceptionMessage()
    {
        using var client = CreateClientWithCheck(() => throw new InvalidOperationException(SecretDetail));

        using var response = await client.GetAsync(HealthEndpoints.Path, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", body);
        Assert.DoesNotContain(SecretDetail, body);
    }

    [Fact]
    public async Task Get_Health_WhenCheckDegraded_Returns200Degraded()
    {
        using var client = CreateClientWithCheck(() => HealthCheckResult.Degraded(SecretDetail));

        using var response = await client.GetAsync(HealthEndpoints.Path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Degraded", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Get_Health_IsNotCacheable()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(HealthEndpoints.Path, TestContext.Current.CancellationToken);

        var cacheControl = response.Headers.CacheControl;
        Assert.NotNull(cacheControl);
        Assert.True(cacheControl.NoStore || cacheControl.NoCache, $"Cache-Control was '{cacheControl}'.");
    }

    [Fact]
    public async Task Get_UnknownHealthPath_Returns404()
    {
        using var client = _factory.CreateClient();

        using var known = await client.GetAsync("/health", TestContext.Current.CancellationToken);
        using var unknown = await client.GetAsync("/healthz", TestContext.Current.CancellationToken);

        Assert.Equal("/health", HealthEndpoints.Path);
        Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    private HttpClient CreateClientWithCheck(Func<HealthCheckResult> check)
    {
        return _factory
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddHealthChecks().AddCheck("failing", check)))
            .CreateClient();
    }
}
