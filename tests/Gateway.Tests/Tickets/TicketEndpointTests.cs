using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

public class TicketEndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Tenant = "acme";
    private const string SecretDetail = "secret-detail";
    private const string Subject = "Order not delivered";
    private const string Body = "My order #42 never arrived.";
    private const string RequesterId = "user-42";

    private readonly WebApplicationFactory<Program> _factory;

    public TicketEndpointTests(WebApplicationFactory<Program> factory)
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

    public static TheoryData<string[]> InvalidTenantHeaders => new(
        [],
        [""],
        ["ACME"],
        ["acme corp"],
        ["../x"],
        [new string('a', 64)],
        ["acme", "acme"]);

    [Theory]
    [MemberData(nameof(InvalidTenantHeaders))]
    public async Task Post_InvalidTenantHeader_Returns400AndCallsNothing(string[] headerValues)
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);

        using var response = await PostAsync(client, ValidBody(), headerValues);

        await AssertValidationProblemAsync(response, TicketEndpoints.TenantHeader);
        Assert.Empty(store.Tickets);
        Assert.Empty(publisher.Messages);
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

        using var response = await SendAsync(client, new StringContent(json, Encoding.UTF8, "application/json"), [Tenant]);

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
        using var tooLarge = await SendAsync(client, new StringContent(JsonSerializer.Serialize(large), Encoding.UTF8, "application/json"), [Tenant]);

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
    public async Task Post_PublishFails_Returns503()
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher { ExceptionToThrow = new TimeoutException(SecretDetail) };
        using var client = CreateClient(store, publisher);

        using var response = await PostAsync(client, ValidBody());

        await AssertUnavailableAsync(response, nameof(TimeoutException));
        Assert.Single(store.Tickets);
        Assert.Single(publisher.Messages);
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
    public async Task Post_PublishTimesOut_Returns503()
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher { WaitUntilCancelled = true };
        using var client = CreateClient(store, publisher, TimeSpan.FromMilliseconds(200));

        var stopwatch = Stopwatch.StartNew();
        using var response = await PostAsync(client, ValidBody());
        stopwatch.Stop();

        await AssertUnavailableAsync(response, nameof(OperationCanceledException));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"Took {stopwatch.Elapsed}.");
        Assert.True(publisher.ObservedCancellation);
        Assert.Single(store.Tickets);
    }

    [Fact]
    public async Task Get_Tickets_Returns405()
    {
        using var client = CreateClient(new FakeTicketStore(), new FakeTicketPublisher());

        using var response = await client.GetAsync(TicketEndpoints.Path, Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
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

        Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void Startup_NonPositiveMaxRequestBodySize_Fails(string value)
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Tickets:MaxRequestBodySize", value));

        Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
    }

    private HttpClient CreateClient(
        FakeTicketStore store,
        FakeTicketPublisher publisher,
        TimeSpan? dependencyTimeout = null,
        long? maxRequestBodySize = null)
    {
        return _factory
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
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

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Dictionary<string, object?> body, string[]? tenantHeader = null)
    {
        return SendAsync(client, JsonContent.Create(body), tenantHeader ?? [Tenant]);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpContent content, string[] tenantHeader)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TicketEndpoints.Path) { Content = content };
        if (tenantHeader.Length > 0)
        {
            request.Headers.TryAddWithoutValidation(TicketEndpoints.TenantHeader, tenantHeader);
        }

        return await client.SendAsync(request, Ct);
    }

    private async Task AssertRejectedAsync(HttpContent content, HttpStatusCode expected)
    {
        var store = new FakeTicketStore();
        var publisher = new FakeTicketPublisher();
        using var client = CreateClient(store, publisher);

        using var response = await SendAsync(client, content, [Tenant]);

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
