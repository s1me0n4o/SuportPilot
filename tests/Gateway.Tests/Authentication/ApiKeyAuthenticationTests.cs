using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Gateway.Tests.Tickets;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Authentication;

public class ApiKeyAuthenticationTests : IClassFixture<GatewayAppFactory>
{
    private const string HeaderName = ApiKeyAuthenticationHandler.HeaderName;
    private const string TenantHeader = "X-Tenant-Id";

    private readonly GatewayAppFactory _factory;

    public ApiKeyAuthenticationTests(GatewayAppFactory factory)
    {
        _factory = factory;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Header values to send; an empty array sends no header at all.</summary>
    public static TheoryData<string, string[]> InvalidKeyHeaders => new()
    {
        { "missing", [] },
        { "empty", [""] },
        { "unknown", ["sp_unknown-key"] },
        { "one char changed", [TestApiKeys.AcmeOneCharChanged] },
        { "hash instead of key", [ApiKeyHasher.Hash(TestApiKeys.Acme)] },
        { "sent twice", [TestApiKeys.Acme, TestApiKeys.Acme] },
    };

    [Theory]
    [MemberData(nameof(InvalidKeyHeaders))]
    public async Task Post_MissingOrInvalidKey_Returns401AndCallsNothing(string description, string[] headerValues)
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);

        using var request = new HttpRequestMessage(HttpMethod.Post, TicketEndpoints.Path) { Content = JsonContent.Create(ValidBody()) };
        AddKey(request, headerValues);
        using var response = await client.SendAsync(request, Ct);

        await AssertUnauthorizedAsync(response, description);
        Assert.Empty(store.Tickets);
        Assert.Empty(publisher.Messages);
    }

    [Theory]
    [MemberData(nameof(InvalidKeyHeaders))]
    public async Task Get_MissingOrInvalidKey_Returns401AndCallsNothing(string description, string[] headerValues)
    {
        var store = new FakeTicketStore { GetResult = new TicketView(Guid.CreateVersion7(), TicketStatus.Pending, null) };
        using var client = CreateClient(store, new FakeTicketPublisher());

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{TicketEndpoints.Path}/{Guid.CreateVersion7()}");
        AddKey(request, headerValues);
        using var response = await client.SendAsync(request, Ct);

        await AssertUnauthorizedAsync(response, description);
        Assert.Empty(store.GetCalls);
    }

    [Fact]
    public async Task Post_TenantHeaderNamingOtherTenant_IsIgnored()
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);

        using var request = new HttpRequestMessage(HttpMethod.Post, TicketEndpoints.Path) { Content = JsonContent.Create(ValidBody()) };
        request.Headers.Add(HeaderName, TestApiKeys.Acme);
        request.Headers.Add(TenantHeader, TestApiKeys.OtherTenant);
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(TestApiKeys.AcmeTenant, Assert.Single(store.Tickets).TenantId);
        Assert.Equal(TestApiKeys.AcmeTenant, Assert.Single(publisher.Messages).TenantId);
    }

    [Theory]
    [InlineData(TestApiKeys.AcmeTenant)]
    [InlineData(TestApiKeys.OtherTenant)]
    public async Task Post_ValidKey_StoresTicketForKeyTenant(string tenant)
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);

        using var request = new HttpRequestMessage(HttpMethod.Post, TicketEndpoints.Path) { Content = JsonContent.Create(ValidBody()) };
        request.Headers.Add(HeaderName, TestApiKeys.KeyFor(tenant));
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(tenant, Assert.Single(store.Tickets).TenantId);
        Assert.Equal(tenant, Assert.Single(publisher.Messages).TenantId);
    }

    [Theory]
    [InlineData(TestApiKeys.AcmeTenant, TestApiKeys.OtherTenant)]
    [InlineData(TestApiKeys.OtherTenant, TestApiKeys.AcmeTenant)]
    public async Task Get_QueriesStoreWithKeyTenant(string keyTenant, string headerTenant)
    {
        var id = Guid.CreateVersion7();
        var store = new FakeTicketStore { GetResult = null };
        using var client = CreateClient(store, new FakeTicketPublisher());

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{TicketEndpoints.Path}/{id}");
        request.Headers.Add(HeaderName, TestApiKeys.KeyFor(keyTenant));
        request.Headers.Add(TenantHeader, headerTenant);
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal((id, keyTenant), Assert.Single(store.GetCalls));
    }

    [Fact]
    public async Task Post_OversizedBodyWithoutKey_Returns401()
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);
        var json = JsonSerializer.Serialize(OversizedBody());

        using var withLength = new HttpRequestMessage(HttpMethod.Post, TicketEndpoints.Path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        using var lengthResponse = await client.SendAsync(withLength, Ct);

        var streamContent = new StreamContent(new UnknownLengthStream(Encoding.UTF8.GetBytes(json)));
        streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var withoutLength = new HttpRequestMessage(HttpMethod.Post, TicketEndpoints.Path) { Content = streamContent };
        withoutLength.Headers.Add(HeaderName, "sp_unknown-key");
        using var streamResponse = await client.SendAsync(withoutLength, Ct);

        await AssertUnauthorizedAsync(lengthResponse, "oversized with Content-Length, no key");
        await AssertUnauthorizedAsync(streamResponse, "oversized without Content-Length, unknown key");
        Assert.Empty(store.Tickets);
        Assert.Empty(publisher.Messages);
    }

    [Fact]
    public async Task Post_OversizedBodyWithValidKey_StillReturns413()
    {
        var store = new FakeTicketStore();
        using var client = CreateClient(store, new FakeTicketPublisher());

        using var request = new HttpRequestMessage(HttpMethod.Post, TicketEndpoints.Path)
        {
            Content = new StringContent(JsonSerializer.Serialize(OversizedBody()), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(HeaderName, TestApiKeys.Acme);
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(store.Tickets);
    }

    [Fact]
    public async Task Health_WithoutKey_Returns200()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(HealthEndpoints.Path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Health_WithInvalidKey_Returns200()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(HeaderName, "sp_unknown-key");

        using var response = await client.GetAsync(HealthEndpoints.Path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("Sha256", "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("Sha256", "abcdef0123456789abcdef0123456789abcdef0123456789abcdef012345678")]
    [InlineData("TenantId", "ACME")]
    [InlineData("Name", "")]
    public void Startup_InvalidKeyConfig_Fails(string field, string value)
    {
        var setting = $"{ApiKeyOptions.SectionName}:Keys:0:{field}";
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting(setting, value));

        StartupAssert.Fails(factory);

        var exception = StartupAssert.OptionsValidationFails<ApiKeyOptions>(
            (services, configuration) => services.AddApiKeyAuthentication(configuration),
            KeySettings(new KeyValuePair<string, string?>(setting, value)));
        Assert.Contains("ApiKeys:Keys:0", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(TestApiKeys.Entries[0].Sha256, exception.Message, StringComparison.OrdinalIgnoreCase);
        if (field == "Sha256")
        {
            Assert.DoesNotContain(value, exception.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Startup_DuplicateHashAcrossTenants_Fails()
    {
        var setting = $"{ApiKeyOptions.SectionName}:Keys:1:Sha256";
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting(setting, TestApiKeys.Entries[0].Sha256));

        StartupAssert.Fails(factory);

        var exception = StartupAssert.OptionsValidationFails<ApiKeyOptions>(
            (services, configuration) => services.AddApiKeyAuthentication(configuration),
            KeySettings(new KeyValuePair<string, string?>(setting, TestApiKeys.Entries[0].Sha256)));
        Assert.DoesNotContain(TestApiKeys.Entries[0].Sha256, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("1")]
    [InlineData("refundapprover")]
    [InlineData("Tickets,RefundApprover")]
    [InlineData(" RefundApprover")]
    public void UnknownRole_FailsStartup(string value)
    {
        var setting = $"{ApiKeyOptions.SectionName}:Keys:0:Role";
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting(setting, value));

        StartupAssert.Fails(factory);

        var exception = StartupAssert.OptionsValidationFails<ApiKeyOptions>(
            (services, configuration) => services.AddApiKeyAuthentication(configuration),
            KeySettings(new KeyValuePair<string, string?>(setting, value)));
        Assert.Contains("ApiKeys:Keys:0 ('acme-test'): Role must be one of Tickets, RefundApprover.", exception.Message, StringComparison.Ordinal);
        foreach (var entry in TestApiKeys.Entries)
        {
            Assert.DoesNotContain(entry.Sha256, exception.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void KeyConfig_RoleOmittedOrSet_BindsTheRole()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
            [
                new($"{ApiKeyOptions.SectionName}:Keys:0:Name", "acme-main"),
                new($"{ApiKeyOptions.SectionName}:Keys:0:TenantId", "acme"),
                new($"{ApiKeyOptions.SectionName}:Keys:0:Sha256", ApiKeyHasher.Hash("sp_role-test-a")),
                new($"{ApiKeyOptions.SectionName}:Keys:1:Name", "acme-approver"),
                new($"{ApiKeyOptions.SectionName}:Keys:1:TenantId", "acme"),
                new($"{ApiKeyOptions.SectionName}:Keys:1:Sha256", ApiKeyHasher.Hash("sp_role-test-b")),
                new($"{ApiKeyOptions.SectionName}:Keys:1:Role", "RefundApprover"),
                new($"{ApiKeyOptions.SectionName}:Keys:1:Approver", "jane.doe"),
            ])
            .Build();
        var services = new ServiceCollection();
        services.AddApiKeyAuthentication(configuration);
        using var provider = services.BuildServiceProvider();

        var keys = provider.GetRequiredService<IOptions<ApiKeyOptions>>().Value.Keys;
        Assert.Equal([ApiKeyRole.Tickets, ApiKeyRole.RefundApprover], keys.Select(key => key.Role));
        Assert.Equal([null, "jane.doe"], keys.Select(key => key.Approver));
    }

    // Index 0 is the acme Tickets key, 2 the first acme approver key, 3 the other tenant's approver key and 4 the
    // second acme approver key (see TestApiKeys.Entries).
    [Theory]
    [InlineData(2, "", "Approver is required")]
    [InlineData(2, "Jane.Doe", "Approver is required")]
    [InlineData(2, "jane doe", "Approver is required")]
    [InlineData(2, "a12345678901234567890123456789012345678901234567890123456789012345", "Approver is required")]
    [InlineData(0, "jane.doe", "Approver is only allowed on a RefundApprover key")]
    [InlineData(4, TestApiKeys.AcmeApproverPerson, "one key per human approver")]
    public void Startup_InvalidApproverConfig_Fails(int index, string approver, string expectedMessage)
    {
        var setting = $"{ApiKeyOptions.SectionName}:Keys:{index}:Approver";
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting(setting, approver));

        StartupAssert.Fails(factory);

        var exception = StartupAssert.OptionsValidationFails<ApiKeyOptions>(
            (services, configuration) => services.AddApiKeyAuthentication(configuration),
            KeySettings(new KeyValuePair<string, string?>(setting, approver)));
        Assert.Contains($"ApiKeys:Keys:{index} ('{TestApiKeys.Entries[index].Name}')", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(TestApiKeys.Entries[index].Sha256, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SameApproverInAnotherTenant_Starts()
    {
        // Key 3 is the other tenant's approver key: the acme approver may hold a key there too.
        var setting = $"{ApiKeyOptions.SectionName}:Keys:3:Approver";
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting(setting, TestApiKeys.AcmeApproverPerson));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthEndpoints.Path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TestApiKeys.AcmeApproverPerson, factory.Services.GetRequiredService<IOptions<ApiKeyOptions>>().Value.Keys[3].Approver);
    }

    [Theory]
    [InlineData(TestApiKeys.AcmeApprover, TestApiKeys.AcmeApproverPerson)]
    [InlineData(TestApiKeys.AcmeSecondApprover, TestApiKeys.AcmeSecondApproverPerson)]
    [InlineData(TestApiKeys.OtherApprover, TestApiKeys.OtherApproverPerson)]
    [InlineData(TestApiKeys.Acme, null)]
    [InlineData(TestApiKeys.Other, null)]
    public async Task AuthenticatedKey_CarriesApproverClaimOnlyForApproverKeys(string key, string? expectedApprover)
    {
        var principals = new System.Collections.Concurrent.ConcurrentQueue<System.Security.Claims.ClaimsPrincipal>();
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IStartupFilter>(new CapturePrincipalStartupFilter(principals))));
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, HealthEndpoints.Path);
        request.Headers.Add(HeaderName, key);
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var principal = Assert.Single(principals);
        Assert.Equal(expectedApprover, principal.FindFirst(TenantClaims.ApproverClaimType)?.Value);
        if (expectedApprover is null)
        {
            Assert.Throws<InvalidOperationException>(() => TenantClaims.GetApprover(principal));
        }
        else
        {
            Assert.Equal(expectedApprover, TenantClaims.GetApprover(principal));
        }
    }

    /// <summary>Authenticates each request with the API key scheme and keeps the resulting principal.</summary>
    private sealed class CapturePrincipalStartupFilter(
        System.Collections.Concurrent.ConcurrentQueue<System.Security.Claims.ClaimsPrincipal> principals) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                var result = await context.AuthenticateAsync(ApiKeyAuthenticationHandler.SchemeName);
                if (result.Principal is not null)
                {
                    principals.Enqueue(result.Principal);
                }

                await nextMiddleware(context);
            });
            next(app);
        };
    }

    [Fact]
    public void ValidKeyConfig_PassesValidation()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(KeySettings())
            .Build();
        services.AddApiKeyAuthentication(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(TestApiKeys.Entries.Count, provider.GetRequiredService<IOptions<ApiKeyOptions>>().Value.Keys.Count);
    }

    /// <summary>The test keys as the factory configures them, with <paramref name="overrides"/> applied last.</summary>
    private static List<KeyValuePair<string, string?>> KeySettings(params KeyValuePair<string, string?>[] overrides)
    {
        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < TestApiKeys.Entries.Count; i++)
        {
            var entry = TestApiKeys.Entries[i];
            var prefix = $"{ApiKeyOptions.SectionName}:Keys:{i}:";
            settings[prefix + nameof(ApiKeyEntry.Name)] = entry.Name;
            settings[prefix + nameof(ApiKeyEntry.TenantId)] = entry.TenantId;
            settings[prefix + nameof(ApiKeyEntry.Sha256)] = entry.Sha256;
            settings[prefix + nameof(ApiKeyEntry.Role)] = entry.Role.ToString();
            if (entry.Approver is not null)
            {
                settings[prefix + nameof(ApiKeyEntry.Approver)] = entry.Approver;
            }
        }

        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        return [.. settings];
    }

    [Fact]
    public async Task NoKeysConfigured_TicketRequestsReturn401()
    {
        using var factory = new GatewayAppFactory { ConfigureApiKeys = false };
        var store = new FakeTicketStore { GetResult = new TicketView(Guid.CreateVersion7(), TicketStatus.Pending, null) };
        var publisher = new FakeTicketPublisher();
        using var client = factory
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ITicketStore>(store);
                services.AddSingleton<ITicketPublisher>(publisher);
            }))
            .CreateClient();

        Assert.Empty(factory.Services.GetRequiredService<IOptions<ApiKeyOptions>>().Value.Keys);

        using var post = new HttpRequestMessage(HttpMethod.Post, TicketEndpoints.Path) { Content = JsonContent.Create(ValidBody()) };
        post.Headers.Add(HeaderName, TestApiKeys.Acme);
        using var postResponse = await client.SendAsync(post, Ct);
        using var get = new HttpRequestMessage(HttpMethod.Get, $"{TicketEndpoints.Path}/{Guid.CreateVersion7()}");
        get.Headers.Add(HeaderName, TestApiKeys.Acme);
        using var getResponse = await client.SendAsync(get, Ct);
        using var health = await client.GetAsync(HealthEndpoints.Path, Ct);

        await AssertUnauthorizedAsync(postResponse, "post without configured keys");
        await AssertUnauthorizedAsync(getResponse, "get without configured keys");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Empty(store.Tickets);
        Assert.Empty(store.GetCalls);
        Assert.Empty(publisher.Messages);
    }

    [Fact]
    public async Task Logs_NeverContainKeyOrHash()
    {
        var logs = new CapturingLoggerProvider();
        var store = new FakeTicketStore { GetResult = null };
        using var client = CreateClient(store, new FakeTicketPublisher(), logs);

        string[] presented = [TestApiKeys.Acme, TestApiKeys.AcmeOneCharChanged, "sp_unknown-key"];
        foreach (var key in presented)
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, TicketEndpoints.Path) { Content = JsonContent.Create(ValidBody()) };
            post.Headers.Add(HeaderName, key);
            using var postResponse = await client.SendAsync(post, Ct);
            using var get = new HttpRequestMessage(HttpMethod.Get, $"{TicketEndpoints.Path}/{Guid.CreateVersion7()}");
            get.Headers.Add(HeaderName, key);
            using var getResponse = await client.SendAsync(get, Ct);
        }

        var text = logs.AllText;
        // The capture really runs at Trace/Debug and sees the authentication handler.
        Assert.Contains(logs.Lines, line => line.StartsWith("Debug:", StringComparison.Ordinal) || line.StartsWith("Trace:", StringComparison.Ordinal));
        Assert.Contains(ApiKeyAuthenticationHandler.SchemeName, text, StringComparison.Ordinal);
        foreach (var key in presented)
        {
            Assert.DoesNotContain(key, text, StringComparison.Ordinal);
            Assert.DoesNotContain(ApiKeyHasher.Hash(key), text, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var entry in TestApiKeys.Entries)
        {
            Assert.DoesNotContain(entry.Sha256, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private HttpClient CreateClient(FakeTicketStore store, FakeTicketPublisher publisher, ILoggerProvider? loggerProvider = null)
    {
        return _factory
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                if (loggerProvider is not null)
                {
                    services.AddSingleton(loggerProvider);
                    // A provider-specific rule wins over the category rules in appsettings.
                    services.AddLogging(logging => logging.AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace));
                }

                services.AddSingleton<ITicketStore>(store);
                services.AddSingleton<ITicketPublisher>(publisher);
            }))
            .CreateClient();
    }

    private static void AddKey(HttpRequestMessage request, string[] headerValues)
    {
        if (headerValues.Length > 0)
        {
            request.Headers.TryAddWithoutValidation(HeaderName, headerValues);
        }
    }

    private static async Task AssertUnauthorizedAsync(HttpResponseMessage response, string description)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{description}: got {(int)response.StatusCode}.");
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("ApiKey", Assert.Single(response.Headers.WwwAuthenticate).ToString());
    }

    private static Dictionary<string, object?> ValidBody() => new()
    {
        ["subject"] = "Order not delivered",
        ["body"] = "My order #42 never arrived.",
        ["requesterId"] = "user-42",
    };

    private static Dictionary<string, object?> OversizedBody()
    {
        var body = ValidBody();
        body["body"] = new string('b', 70_000);
        return body;
    }
}
