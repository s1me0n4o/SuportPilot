using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Gateway.Tests.Authentication;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

public class TicketEndpointTests : IClassFixture<GatewayAppFactory>
{
    private const string Tenant = TestApiKeys.AcmeTenant;
    private const string SecretDetail = "secret-detail";
    private const string Subject = "Order not delivered";
    private const string Body = "My order #42 never arrived.";
    private const string RequesterId = "user-42";

    private readonly GatewayAppFactory _factory;

    public TicketEndpointTests(GatewayAppFactory factory)
    {
        _factory = factory;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Post_ValidTicket_Returns202WithIdAndLocation()
    {
        using var client = CreateClient(new FakeTicketStore(), new FakeTicketPublisher());

        using var response = await PostAsync(client, ValidBody());

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var (id, status) = await ReadAcceptedAsync(response);
        Assert.NotEqual(Guid.Empty, id);
        Assert.Equal("Pending", status);
        Assert.Equal($"/tickets/{id}", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Post_ValidTicket_StoresPendingTicket()
    {
        var store = new FakeTicketStore();
        using var client = CreateClient(store, new FakeTicketPublisher());

        var start = DateTimeOffset.UtcNow;
        using var response = await PostAsync(client, ValidBody());
        var end = DateTimeOffset.UtcNow;

        var (id, _) = await ReadAcceptedAsync(response);
        var ticket = Assert.Single(store.Tickets);
        Assert.Equal(id, ticket.Id);
        Assert.Equal(Tenant, ticket.TenantId);
        Assert.Equal(Subject, ticket.Subject);
        Assert.Equal(Body, ticket.Body);
        Assert.Equal(RequesterId, ticket.RequesterId);
        Assert.Equal(TicketStatus.Pending, ticket.Status);
        Assert.InRange(ticket.CreatedAt, start, end);
    }

    [Fact]
    public async Task Post_ValidTicket_PublishesAfterStoring()
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);

        using var response = await PostAsync(client, ValidBody());

        var (id, _) = await ReadAcceptedAsync(response);
        var ticket = Assert.Single(store.Tickets);
        var message = Assert.Single(publisher.Messages);
        Assert.Equal(
            new TicketSubmitted(id, Tenant, RequesterId, Subject, Body, ticket.CreatedAt),
            message);
        Assert.True(store.Sequences[0] < publisher.Sequences[0], "The ticket must be stored before it is published.");
    }

    [Fact]
    public async Task Post_ValidTicket_PublishesThenMarksPublished()
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);

        var start = DateTimeOffset.UtcNow;
        using var response = await PostAsync(client, ValidBody());
        var end = DateTimeOffset.UtcNow;

        var (id, _) = await ReadAcceptedAsync(response);
        Assert.Equal(id, Assert.Single(publisher.Messages).TicketId);
        var mark = Assert.Single(store.MarkPublishedCalls);
        Assert.Equal(id, mark.Id);
        Assert.InRange(mark.PublishedAt, start, end);
        Assert.True(store.Sequences[0] < publisher.Sequences[0], "The ticket must be stored before it is published.");
        Assert.True(publisher.Sequences[0] < mark.Sequence, "The ticket must be published before it is marked published.");
    }

    [Fact]
    public async Task Post_BodyTenantIdAndId_AreIgnored()
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);
        var forgedId = Guid.NewGuid();
        var body = ValidBody();
        body["tenantId"] = "other";
        body["id"] = forgedId;
        body["status"] = "Done";

        using var response = await PostAsync(client, body);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var (id, status) = await ReadAcceptedAsync(response);
        Assert.NotEqual(forgedId, id);
        Assert.Equal("Pending", status);
        var ticket = Assert.Single(store.Tickets);
        Assert.Equal(Tenant, ticket.TenantId);
        Assert.Equal(id, ticket.Id);
        Assert.Equal(TicketStatus.Pending, ticket.Status);
        var message = Assert.Single(publisher.Messages);
        Assert.Equal(Tenant, message.TenantId);
        Assert.Equal(id, message.TicketId);
    }

    [Fact]
    public async Task Post_TwoTickets_GetDistinctIds()
    {
        using var client = CreateClient(new FakeTicketStore(), new FakeTicketPublisher());

        using var first = await PostAsync(client, ValidBody());
        using var second = await PostAsync(client, ValidBody());

        var (firstId, _) = await ReadAcceptedAsync(first);
        var (secondId, _) = await ReadAcceptedAsync(second);
        Assert.NotEqual(firstId, secondId);
    }

    [Theory]
    [InlineData("subject", null)]
    [InlineData("subject", "   ")]
    [InlineData("subject", 201)]
    [InlineData("body", null)]
    [InlineData("body", "")]
    [InlineData("body", 10_001)]
    [InlineData("requesterId", null)]
    [InlineData("requesterId", 101)]
    [InlineData("requesterId", "user 42")]
    [InlineData("subject", "bad\0subject")]
    [InlineData("body", "bad\0body")]
    [InlineData("requesterId", "user\0")]
    public async Task Post_InvalidField_Returns400AndCallsNothing(string field, object? value)
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);
        var body = ValidBody();
        if (value is null)
        {
            body.Remove(field);
        }
        else
        {
            body[field] = value is int length ? new string('x', length) : value;
        }

        using var response = await PostAsync(client, body);

        await AssertValidationProblemAsync(response, field);
        Assert.Empty(store.Tickets);
        Assert.Empty(publisher.Messages);
    }

    [Fact]
    public async Task Post_BoundaryLengths_AreAccepted()
    {
        var store = new FakeTicketStore();
        using var client = CreateClient(store, new FakeTicketPublisher());
        var body = ValidBody();
        body["subject"] = new string('s', 200);
        body["body"] = new string('b', 10_000);
        body["requesterId"] = new string('r', 100);

        using var response = await PostAsync(client, body);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Single(store.Tickets);
    }

    [Fact]
    public async Task Post_OversizedBodyWithContentLength_Returns413AndCallsNothing()
    {
        var json = JsonSerializer.Serialize(OversizedBody());

        await AssertRejectedAsync(new StringContent(json, Encoding.UTF8, "application/json"), HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task Post_OversizedBodyWithoutContentLength_Returns413AndCallsNothing()
    {
        var content = new StreamContent(new UnknownLengthStream(JsonSerializer.SerializeToUtf8Bytes(OversizedBody())));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        await AssertRejectedAsync(content, HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task Post_MaxLengthFieldsFullyEscaped_FitUnderDefaultLimit()
    {
        var store = new FakeTicketStore();
        using var client = CreateClient(store, new FakeTicketPublisher());
        var body = ValidBody();
        body["subject"] = new string('é', 200);
        body["body"] = new string('é', 10_000);
        body["requesterId"] = new string('r', 100);
        var json = JsonSerializer.Serialize(body);
        Assert.Contains("\\u00E9", json);
        Assert.True(Encoding.UTF8.GetByteCount(json) > 60_000);

        using var response = await SendAsync(client, new StringContent(json, Encoding.UTF8, "application/json"), TestApiKeys.Acme);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Single(store.Tickets);
    }

    [Fact]
    public async Task Post_ConfiguredSizeLimit_IsApplied()
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher, maxRequestBodySize: 200);
        var large = ValidBody();
        large["body"] = new string('b', 300);

        using var small = await PostAsync(client, ValidBody());
        using var tooLarge = await SendAsync(client, new StringContent(JsonSerializer.Serialize(large), Encoding.UTF8, "application/json"), TestApiKeys.Acme);

        Assert.Equal(HttpStatusCode.Accepted, small.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Single(store.Tickets);
        Assert.Single(publisher.Messages);
    }

    [Fact]
    public async Task Post_MalformedJson_Returns400()
    {
        await AssertRejectedAsync(new StringContent("{\"subject\": ", Encoding.UTF8, "application/json"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Post_WrongJsonType_Returns400()
    {
        await AssertRejectedAsync(new StringContent("{\"subject\": 42}", Encoding.UTF8, "application/json"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Post_EmptyBody_Returns400()
    {
        await AssertRejectedAsync(new StringContent(string.Empty, Encoding.UTF8, "application/json"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Post_NonJsonContentType_Returns415()
    {
        var json = JsonSerializer.Serialize(ValidBody());

        await AssertRejectedAsync(new StringContent(json, Encoding.UTF8, "text/plain"), HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task Post_StoreFails_Returns503AndDoesNotPublish()
    {
        var store = new FakeTicketStore { ExceptionToThrow = new InvalidOperationException(SecretDetail) };
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);

        using var response = await PostAsync(client, ValidBody());

        await AssertUnavailableAsync(response, nameof(InvalidOperationException));
        Assert.Single(store.Tickets);
        Assert.Empty(publisher.Messages);
    }

    [Fact]
    public async Task Post_PublishFails_Returns202AndLeavesTicketUnpublished()
    {
        var logs = new CapturingLoggerProvider();
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher { ExceptionToThrow = new TimeoutException(SecretDetail) };
        using var client = CreateClient(store, publisher, loggerProvider: logs);

        using var response = await PostAsync(client, ValidBody());

        var (id, status) = await ReadAcceptedAsync(response);
        Assert.Equal("Pending", status);
        Assert.Equal($"/tickets/{id}", response.Headers.Location?.OriginalString);
        Assert.Equal(id, Assert.Single(store.Tickets).Id);
        Assert.Single(publisher.Messages);
        Assert.Empty(store.MarkPublishedCalls);
        var warning = Assert.Single(logs.Lines, line => line.Contains("was stored but not published", StringComparison.Ordinal));
        Assert.StartsWith("Warning:", warning, StringComparison.Ordinal);
        Assert.Contains(
            $"Ticket {id} for tenant {Tenant} was stored but not published ({typeof(TimeoutException).FullName}); the outbox relay will publish it.",
            warning);
        Assert.DoesNotContain("could not be accepted", logs.AllText);
        AssertNoSecretsLogged(logs);
    }

    [Fact]
    public async Task Post_MarkPublishedFails_Returns202()
    {
        var logs = new CapturingLoggerProvider();
        var store = new FakeTicketStore { MarkPublishedException = new InvalidOperationException(SecretDetail) };
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher, loggerProvider: logs);

        using var response = await PostAsync(client, ValidBody());

        var (id, _) = await ReadAcceptedAsync(response);
        Assert.Equal($"/tickets/{id}", response.Headers.Location?.OriginalString);
        Assert.Single(publisher.Messages);
        Assert.Equal(id, Assert.Single(store.MarkPublishedCalls).Id);
        var warning = Assert.Single(logs.Lines, line => line.Contains("was published but not marked", StringComparison.Ordinal));
        Assert.StartsWith("Warning:", warning, StringComparison.Ordinal);
        Assert.Contains(
            $"Ticket {id} for tenant {Tenant} was published but not marked ({typeof(InvalidOperationException).FullName}); the outbox relay may publish it again.",
            warning);
        Assert.DoesNotContain("was stored but not published", logs.AllText);
        AssertNoSecretsLogged(logs);
    }

    [Fact]
    public async Task Post_StoreTimesOut_Returns503()
    {
        var store = new FakeTicketStore { WaitUntilCancelled = true };
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher, TimeSpan.FromMilliseconds(200));

        var stopwatch = Stopwatch.StartNew();
        using var response = await PostAsync(client, ValidBody());
        stopwatch.Stop();

        await AssertUnavailableAsync(response, nameof(OperationCanceledException));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"Took {stopwatch.Elapsed}.");
        Assert.True(store.ObservedCancellation);
        Assert.Empty(publisher.Messages);
    }

    [Fact]
    public async Task Post_PublishTimesOut_Returns202()
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher { WaitUntilCancelled = true };
        using var client = CreateClient(store, publisher, TimeSpan.FromMilliseconds(200));

        var stopwatch = Stopwatch.StartNew();
        using var response = await PostAsync(client, ValidBody());
        stopwatch.Stop();

        var (id, _) = await ReadAcceptedAsync(response);
        Assert.Equal($"/tickets/{id}", response.Headers.Location?.OriginalString);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"Took {stopwatch.Elapsed}.");
        Assert.True(publisher.ObservedCancellation);
        Assert.Equal(id, Assert.Single(store.Tickets).Id);
        Assert.Empty(store.MarkPublishedCalls);
    }

    [Fact]
    public async Task Get_Tickets_Returns405()
    {
        using var client = CreateClient(new FakeTicketStore(), new FakeTicketPublisher());

        using var response = await client.GetAsync(TicketEndpoints.Path, Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task Get_PendingTicket_Returns200WithNullAnswer()
    {
        var id = Guid.CreateVersion7();
        var store = new FakeTicketStore { GetResult = new TicketView(id, TicketStatus.Pending, null) };
        using var client = CreateClient(store, new FakeTicketPublisher());

        using var response = await GetTicketAsync(client, id.ToString());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var root = document.RootElement;
        Assert.Equal(["id", "status", "answer"], root.EnumerateObject().Select(property => property.Name));
        Assert.Equal(id, root.GetProperty("id").GetGuid());
        Assert.Equal("Pending", root.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("answer").ValueKind);
        Assert.Equal((id, Tenant), Assert.Single(store.GetCalls));
    }

    [Fact]
    public async Task Get_AnsweredTicket_Returns200WithAnswer()
    {
        var id = Guid.CreateVersion7();
        const string answer = "Your order ships tomorrow. ✓";
        var store = new FakeTicketStore { GetResult = new TicketView(id, TicketStatus.Answered, answer) };
        using var client = CreateClient(store, new FakeTicketPublisher());

        using var response = await GetTicketAsync(client, id.ToString(), TestApiKeys.Other);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var root = document.RootElement;
        Assert.Equal(id, root.GetProperty("id").GetGuid());
        Assert.Equal("Answered", root.GetProperty("status").GetString());
        Assert.Equal(answer, root.GetProperty("answer").GetString());
        Assert.Equal((id, TestApiKeys.OtherTenant), Assert.Single(store.GetCalls));
    }

    [Fact]
    public async Task Get_PendingTicketWithStoredAnswer_ReturnsNullAnswer()
    {
        var id = Guid.CreateVersion7();
        var store = new FakeTicketStore { GetResult = new TicketView(id, TicketStatus.Pending, "stray answer") };
        using var client = CreateClient(store, new FakeTicketPublisher());

        using var response = await GetTicketAsync(client, id.ToString());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("stray answer", body);
        using var document = JsonDocument.Parse(body);
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("answer").ValueKind);
    }

    [Theory]
    [InlineData(TestApiKeys.AcmeTenant)]
    [InlineData(TestApiKeys.OtherTenant)]
    public async Task Get_UnknownOrOtherTenant_Returns404(string tenant)
    {
        var id = Guid.CreateVersion7();
        var store = new FakeTicketStore { GetResult = null };
        using var client = CreateClient(store, new FakeTicketPublisher());

        using var response = await GetTicketAsync(client, id.ToString(), TestApiKeys.KeyFor(tenant));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal((id, tenant), Assert.Single(store.GetCalls));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("123")]
    [InlineData("0193a1b2-c3d4-7e5f-8a9b")]
    public async Task Get_NonGuidId_Returns404(string id)
    {
        var store = new FakeTicketStore { GetResult = new TicketView(Guid.CreateVersion7(), TicketStatus.Pending, null) };
        using var client = CreateClient(store, new FakeTicketPublisher());

        using var response = await GetTicketAsync(client, id);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(store.GetCalls);
    }

    [Fact]
    public async Task Get_StoreFails_Returns503()
    {
        var logs = new CapturingLoggerProvider();
        var id = Guid.CreateVersion7();
        var store = new FakeTicketStore { ExceptionToThrow = new InvalidOperationException(SecretDetail) };
        using var client = CreateClient(store, new FakeTicketPublisher(), loggerProvider: logs);

        using var response = await GetTicketAsync(client, id.ToString());

        await AssertReadUnavailableAsync(response);
        Assert.Single(store.GetCalls);
        var error = Assert.Single(logs.Lines, line => line.Contains("could not be read", StringComparison.Ordinal));
        Assert.Contains(id.ToString(), error);
        Assert.Contains(Tenant, error);
        Assert.Contains(typeof(InvalidOperationException).FullName!, error);
        Assert.DoesNotContain(SecretDetail, logs.AllText);
    }

    [Fact]
    public async Task Get_StoreTimesOut_Returns503()
    {
        var store = new FakeTicketStore { WaitUntilCancelled = true };
        using var client = CreateClient(store, new FakeTicketPublisher(), TimeSpan.FromMilliseconds(200));

        var stopwatch = Stopwatch.StartNew();
        using var response = await GetTicketAsync(client, Guid.CreateVersion7().ToString());
        stopwatch.Stop();

        await AssertReadUnavailableAsync(response);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"Took {stopwatch.Elapsed}.");
        Assert.True(store.ObservedCancellation);
    }

    [Theory]
    [InlineData(TestApiKeys.AcmeApprover)]
    [InlineData(TestApiKeys.OtherApprover)]
    public async Task ApproverKey_Gets403(string approverKey)
    {
        var store = new FakeTicketStore { GetResult = new TicketView(Guid.CreateVersion7(), TicketStatus.Pending, null) };
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);

        using var post = await SendAsync(client, JsonContent.Create(ValidBody()), approverKey);
        using var get = await GetTicketAsync(client, Guid.CreateVersion7().ToString(), approverKey);

        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        Assert.Equal(string.Empty, await post.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
        Assert.Equal(string.Empty, await get.Content.ReadAsStringAsync(Ct));
        Assert.Empty(store.Tickets);
        Assert.Empty(store.GetCalls);
        Assert.Empty(publisher.Messages);
    }

    [Fact]
    public void Services_RegisterRealAdaptersWithoutConnecting()
    {
        var services = _factory.Services;

        Assert.IsType<PostgresTicketStore>(services.GetRequiredService<ITicketStore>());
        Assert.IsType<RabbitMqTicketPublisher>(services.GetRequiredService<ITicketPublisher>());
        Assert.Same(TimeProvider.System, services.GetRequiredService<TimeProvider>());
        Assert.Equal(TimeSpan.FromSeconds(5), services.GetRequiredService<IOptions<TicketOptions>>().Value.DependencyTimeout);
        Assert.Equal(64 * 1024, services.GetRequiredService<IOptions<TicketOptions>>().Value.MaxRequestBodySize);
    }

    [Fact]
    public void Startup_NonPositiveDependencyTimeout_Fails()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Tickets:DependencyTimeout", "00:00:00"));

        StartupAssert.Fails(factory);

        var exception = StartupAssert.OptionsValidationFails<TicketOptions>(
            (services, configuration) => services.AddTickets(configuration),
            [new("Tickets:DependencyTimeout", "00:00:00")]);
        Assert.Contains("Tickets:DependencyTimeout must be positive.", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void Startup_NonPositiveMaxRequestBodySize_Fails(string value)
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Tickets:MaxRequestBodySize", value));

        StartupAssert.Fails(factory);

        var exception = StartupAssert.OptionsValidationFails<TicketOptions>(
            (services, configuration) => services.AddTickets(configuration),
            [new("Tickets:MaxRequestBodySize", value)]);
        Assert.Contains("Tickets:MaxRequestBodySize must be positive.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultTicketOptions_PassValidation()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddTickets(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(TimeSpan.FromSeconds(5), provider.GetRequiredService<IOptions<TicketOptions>>().Value.DependencyTimeout);
    }

    private HttpClient CreateClient(
        FakeTicketStore store,
        FakeTicketPublisher publisher,
        TimeSpan? dependencyTimeout = null,
        long? maxRequestBodySize = null,
        ILoggerProvider? loggerProvider = null)
    {
        return _factory
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                if (loggerProvider is not null)
                {
                    services.AddSingleton(loggerProvider);
                }

                services.AddSingleton<ITicketStore>(store);
                services.AddSingleton<ITicketPublisher>(publisher);
                if (dependencyTimeout is { } timeout)
                {
                    services.Configure<TicketOptions>(options => options.DependencyTimeout = timeout);
                }

                if (maxRequestBodySize is { } size)
                {
                    services.Configure<TicketOptions>(options => options.MaxRequestBodySize = size);
                }
            }))
            .CreateClient();
    }

    // Well over the 64 KB default; the body field alone also breaks the 10,000-character rule,
    // so a 413 (not a 400) shows the size limit ran before validation.
    private static Dictionary<string, object?> OversizedBody()
    {
        var body = ValidBody();
        body["body"] = new string('b', 70_000);
        return body;
    }

    private static Dictionary<string, object?> ValidBody() => new()
    {
        ["subject"] = Subject,
        ["body"] = Body,
        ["requesterId"] = RequesterId,
    };

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Dictionary<string, object?> body)
    {
        return SendAsync(client, JsonContent.Create(body), TestApiKeys.Acme);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpContent content, string apiKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TicketEndpoints.Path) { Content = content };
        request.Headers.Add(ApiKeyAuthenticationHandler.HeaderName, apiKey);
        return await client.SendAsync(request, Ct);
    }

    private static async Task<HttpResponseMessage> GetTicketAsync(HttpClient client, string id, string apiKey = TestApiKeys.Acme)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{TicketEndpoints.Path}/{id}");
        request.Headers.Add(ApiKeyAuthenticationHandler.HeaderName, apiKey);
        return await client.SendAsync(request, Ct);
    }

    private static void AssertNoSecretsLogged(CapturingLoggerProvider logs)
    {
        Assert.DoesNotContain(SecretDetail, logs.AllText);
        Assert.DoesNotContain(Subject, logs.AllText);
        Assert.DoesNotContain(Body, logs.AllText);
    }

    private static async Task AssertReadUnavailableAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains(TicketEndpoints.ReadUnavailableTitle, body);
        Assert.DoesNotContain(SecretDetail, body);
        Assert.DoesNotContain("Exception", body);
    }

    private async Task AssertRejectedAsync(HttpContent content, HttpStatusCode expected)
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);

        using var response = await SendAsync(client, content, TestApiKeys.Acme);

        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(store.Tickets);
        Assert.Empty(publisher.Messages);
    }

    private static async Task<(Guid Id, string? Status)> ReadAcceptedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return (document.RootElement.GetProperty("id").GetGuid(), document.RootElement.GetProperty("status").GetString());
    }

    private static async Task AssertValidationProblemAsync(HttpResponseMessage response, string expectedKey)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var errors = document.RootElement.GetProperty("errors");
        Assert.True(errors.TryGetProperty(expectedKey, out var messages), $"No error for '{expectedKey}': {errors}");
        Assert.True(messages.GetArrayLength() > 0);
    }

    private static async Task AssertUnavailableAsync(HttpResponseMessage response, string exceptionTypeName)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains(TicketEndpoints.UnavailableTitle, body);
        Assert.DoesNotContain(SecretDetail, body);
        Assert.DoesNotContain(exceptionTypeName, body);
        Assert.DoesNotContain("Exception", body);
    }
}
