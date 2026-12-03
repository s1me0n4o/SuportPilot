using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Gateway.Tests.Authentication;
using SupportPilot.Gateway.Tests.Tickets;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds;

public class RefundRequestEndpointTests : IClassFixture<GatewayAppFactory>
{
    private const string Acme = TestApiKeys.AcmeTenant;
    private const string Other = TestApiKeys.OtherTenant;
    private const string SecretDetail = "secret-detail";
    private const string Reason = "The delivered logo does not match the brief.";

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T09:30:00Z");
    private static readonly DateTimeOffset Created = DateTimeOffset.Parse("2026-12-01T08:00:00Z");

    private readonly GatewayAppFactory _factory;

    public RefundRequestEndpointTests(GatewayAppFactory factory)
    {
        _factory = factory;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> Routes => new()
    {
        { "GET", RefundRequestEndpoints.Path },
        { "POST", $"{RefundRequestEndpoints.Path}/{Guid.CreateVersion7()}/approve" },
        { "POST", $"{RefundRequestEndpoints.Path}/{Guid.CreateVersion7()}/reject" },
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task WrongRole_Gets403(string method, string path)
    {
        var store = new FakeRefundRequestStore();
        using var client = CreateClient(store);

        foreach (var ticketsKey in new[] { TestApiKeys.Acme, TestApiKeys.Other })
        {
            using var response = await SendAsync(client, method, path, ticketsKey);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        }

        Assert.Empty(store.ListCalls);
        Assert.Empty(store.DecideCalls);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task NoKey_Gets401(string method, string path)
    {
        var store = new FakeRefundRequestStore();
        using var client = CreateClient(store);

        foreach (var key in new string?[] { null, "", "sp_unknown-key", TestApiKeys.AcmeApprover[..^1] + "x", ApiKeyHasher.Hash(TestApiKeys.AcmeApprover) })
        {
            using var response = await SendAsync(client, method, path, key);

            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"key '{key}': got {(int)response.StatusCode}.");
            Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
            Assert.Equal("ApiKey", Assert.Single(response.Headers.WwwAuthenticate).ToString());
        }

        Assert.Empty(store.ListCalls);
        Assert.Empty(store.DecideCalls);
    }

    [Fact]
    public async Task List_ReturnsOwnTenantPendingOnly()
    {
        var newer = Request(created: Created.AddHours(2), orderId: "ord-newer");
        var older = Request(created: Created, orderId: "ord-older");
        var store = new FakeRefundRequestStore()
            .Add(Acme, newer)
            .Add(Acme, older)
            .Add(Acme, Request(status: RefundRequestStatus.Approved, decidedAt: Now, decidedBy: "someone"))
            .Add(Acme, Request(status: RefundRequestStatus.Rejected, decidedAt: Now, decidedBy: "someone"))
            .Add(Other, Request(orderId: "ord-other-tenant"));
        using var client = CreateClient(store);

        using var response = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(["items"], document.RootElement.EnumerateObject().Select(property => property.Name));
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal([older.Id, newer.Id], items.Select(item => item.GetProperty("id").GetGuid()));
        Assert.All(items, item => Assert.Equal("Pending", item.GetProperty("status").GetString()));

        var first = items[0];
        Assert.Equal(
            ["id", "ticketId", "requesterId", "orderId", "paymentIds", "amount", "currency", "reason", "status", "createdAt", "decidedAt", "decidedBy"],
            first.EnumerateObject().Select(property => property.Name));
        Assert.Equal(older.TicketId, first.GetProperty("ticketId").GetGuid());
        Assert.Equal("usr-1001", first.GetProperty("requesterId").GetString());
        Assert.Equal("ord-older", first.GetProperty("orderId").GetString());
        Assert.Equal(["pay-1001"], first.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(450.00m, first.GetProperty("amount").GetDecimal());
        Assert.Equal("USD", first.GetProperty("currency").GetString());
        Assert.Equal(Reason, first.GetProperty("reason").GetString());
        Assert.Equal(Created, first.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("decidedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("decidedBy").ValueKind);

        Assert.Equal((Acme, RefundRequestEndpoints.ListLimit), Assert.Single(store.ListCalls));
        Assert.Equal(100, RefundRequestEndpoints.ListLimit);
    }

    [Fact]
    public async Task List_OtherTenantKey_SeesOnlyItsOwnRequests()
    {
        var acme = Request(orderId: "ord-acme");
        var other = Request(orderId: "ord-other");
        var store = new FakeRefundRequestStore().Add(Acme, acme).Add(Other, other);
        using var client = CreateClient(store);

        using var response = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.OtherApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var item = Assert.Single(document.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(other.Id, item.GetProperty("id").GetGuid());
        Assert.Equal((Other, RefundRequestEndpoints.ListLimit), Assert.Single(store.ListCalls));
    }

    [Fact]
    public async Task List_NoPendingRequests_ReturnsEmptyItems()
    {
        var store = new FakeRefundRequestStore();
        using var client = CreateClient(store);

        using var response = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"items\":[]}", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public Task Approve_Decides() => AssertDecidesAsync("approve", RefundRequestStatus.Approved);

    [Fact]
    public Task Reject_Decides() => AssertDecidesAsync("reject", RefundRequestStatus.Rejected);

    private async Task AssertDecidesAsync(string action, RefundRequestStatus expected)
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var logs = new CapturingLoggerProvider();
        using var client = CreateClient(store, loggerProvider: logs);

        // A forged tenant header and query string must not change the tenant or the decider.
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{RefundRequestEndpoints.Path}/{request.Id}/{action}?tenantId={Other}&decidedBy=mallory");
        message.Headers.Add(ApiKeyAuthenticationHandler.HeaderName, TestApiKeys.AcmeApprover);
        message.Headers.Add("X-Tenant-Id", Other);
        using var response = await client.SendAsync(message, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var root = document.RootElement;
        Assert.Equal(request.Id, root.GetProperty("id").GetGuid());
        Assert.Equal(expected.ToString(), root.GetProperty("status").GetString());
        Assert.Equal(TestApiKeys.AcmeApproverName, root.GetProperty("decidedBy").GetString());
        Assert.Equal(Now, root.GetProperty("decidedAt").GetDateTimeOffset());
        Assert.Equal(450.00m, root.GetProperty("amount").GetDecimal());

        Assert.Equal((request.Id, Acme, expected, TestApiKeys.AcmeApproverName, Now), Assert.Single(store.DecideCalls));

        var line = Assert.Single(logs.Lines, line => line.Contains("Refund request", StringComparison.Ordinal));
        Assert.Contains(request.Id.ToString(), line);
        Assert.Contains(Acme, line);
        Assert.Contains(expected.ToString(), line);
        Assert.Contains(TestApiKeys.AcmeApproverName, line);
        Assert.DoesNotContain(Reason, logs.AllText);
        Assert.DoesNotContain("450", logs.AllText);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task Decide_UnknownOrOtherTenant_Gets404(string action)
    {
        var otherTenants = Request();
        var store = new FakeRefundRequestStore().Add(Other, otherTenants);
        using var client = CreateClient(store);

        using var unknown = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{Guid.CreateVersion7()}/{action}", TestApiKeys.AcmeApprover);
        using var foreign = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{otherTenants.Id}/{action}", TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(string.Empty, await unknown.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(string.Empty, await foreign.Content.ReadAsStringAsync(Ct));
        Assert.All(store.DecideCalls, call => Assert.Equal(Acme, call.TenantId));
        Assert.Equal(2, store.DecideCalls.Count);

        // The other tenant's request is still Pending.
        using var list = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.OtherApprover);
        Assert.Contains(otherTenants.Id.ToString(), await list.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("123")]
    public async Task Decide_NonGuidId_Gets404WithoutCallingStore(string id)
    {
        var store = new FakeRefundRequestStore();
        using var client = CreateClient(store);

        using var response = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{id}/approve", TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(store.DecideCalls);
    }

    [Theory]
    [InlineData("approve", RefundRequestStatus.Approved)]
    [InlineData("reject", RefundRequestStatus.Approved)]
    [InlineData("approve", RefundRequestStatus.Rejected)]
    [InlineData("reject", RefundRequestStatus.Rejected)]
    public async Task Decide_AlreadyDecided_Gets409(string action, RefundRequestStatus current)
    {
        var request = Request(status: current, decidedAt: Created.AddHours(1), decidedBy: "first-approver");
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);

        using var response = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/{action}", TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(RefundRequestEndpoints.AlreadyDecidedTitle, document.RootElement.GetProperty("title").GetString());
        Assert.Equal("The refund request has already been decided.", RefundRequestEndpoints.AlreadyDecidedTitle);
    }

    [Fact]
    public async Task Decide_Twice_SecondGets409()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);
        var path = $"{RefundRequestEndpoints.Path}/{request.Id}";

        using var first = await SendAsync(client, "POST", $"{path}/approve", TestApiKeys.AcmeApprover);
        using var second = await SendAsync(client, "POST", $"{path}/reject", TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    public static TheoryData<string, string> StoreRoutes => new()
    {
        { "GET", RefundRequestEndpoints.Path },
        { "POST", $"{RefundRequestEndpoints.Path}/{Guid.CreateVersion7()}/approve" },
        { "POST", $"{RefundRequestEndpoints.Path}/{Guid.CreateVersion7()}/reject" },
    };

    [Theory]
    [MemberData(nameof(StoreRoutes))]
    public async Task Store_Failure_Gets503(string method, string path)
    {
        var logs = new CapturingLoggerProvider();
        var store = new FakeRefundRequestStore { ExceptionToThrow = new InvalidOperationException(SecretDetail + " " + Reason) };
        using var client = CreateClient(store, loggerProvider: logs);

        using var response = await SendAsync(client, method, path, TestApiKeys.AcmeApprover);

        await AssertUnavailableAsync(response);
        var error = Assert.Single(logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal));
        Assert.Contains(Acme, error);
        Assert.Contains(typeof(InvalidOperationException).FullName!, error);
        Assert.DoesNotContain(SecretDetail, logs.AllText);
        Assert.DoesNotContain(Reason, logs.AllText);
    }

    [Theory]
    [MemberData(nameof(StoreRoutes))]
    public async Task Store_Timeout_Gets503(string method, string path)
    {
        var logs = new CapturingLoggerProvider();
        var store = new FakeRefundRequestStore { WaitUntilCancelled = true };
        using var client = CreateClient(store, TimeSpan.FromMilliseconds(200), logs);

        var stopwatch = Stopwatch.StartNew();
        using var response = await SendAsync(client, method, path, TestApiKeys.AcmeApprover);
        stopwatch.Stop();

        await AssertUnavailableAsync(response);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"Took {stopwatch.Elapsed}.");
        Assert.True(store.ObservedCancellation);
        Assert.Contains(logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal)
            && line.Contains("CanceledException", StringComparison.Ordinal));
    }

    [Fact]
    public void Services_RegisterPostgresStore()
    {
        Assert.IsType<PostgresRefundRequestStore>(_factory.Services.GetRequiredService<IRefundRequestStore>());
    }

    private HttpClient CreateClient(
        FakeRefundRequestStore store,
        TimeSpan? dependencyTimeout = null,
        ILoggerProvider? loggerProvider = null)
    {
        return _factory
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                if (loggerProvider is not null)
                {
                    services.AddSingleton(loggerProvider);
                }

                services.AddSingleton<IRefundRequestStore>(store);
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(Now));
                if (dependencyTimeout is { } timeout)
                {
                    services.Configure<TicketOptions>(options => options.DependencyTimeout = timeout);
                }
            }))
            .CreateClient();
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path, string? apiKey)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation(ApiKeyAuthenticationHandler.HeaderName, apiKey);
        }

        return await client.SendAsync(request, Ct);
    }

    private static async Task AssertUnavailableAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(SecretDetail, body);
        Assert.DoesNotContain(Reason, body);
        Assert.DoesNotContain("Exception", body);
    }

    private static RefundRequestView Request(
        RefundRequestStatus status = RefundRequestStatus.Pending,
        DateTimeOffset? created = null,
        string orderId = "ord-1001",
        DateTimeOffset? decidedAt = null,
        string? decidedBy = null) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), "usr-1001", orderId, ["pay-1001"], 450.00m, "USD", Reason, status,
            created ?? Created, decidedAt, decidedBy);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
