using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
            ["id", "ticketId", "requesterId", "orderId", "paymentIds", "amount", "currency", "reason", "status", "kind", "createdAt", "decidedAt", "decidedBy", "approvedBy", "requiredApprovals"],
            first.EnumerateObject().Select(property => property.Name));
        Assert.Equal(older.TicketId, first.GetProperty("ticketId").GetGuid());
        Assert.Equal("usr-1001", first.GetProperty("requesterId").GetString());
        Assert.Equal("ord-older", first.GetProperty("orderId").GetString());
        Assert.Equal(["pay-1001"], first.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(450.00m, first.GetProperty("amount").GetDecimal());
        Assert.Equal("USD", first.GetProperty("currency").GetString());
        Assert.Equal(Reason, first.GetProperty("reason").GetString());
        Assert.Equal("refund", first.GetProperty("kind").GetString());
        Assert.Equal(Created, first.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("decidedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("decidedBy").ValueKind);
        Assert.Empty(first.GetProperty("approvedBy").EnumerateArray());
        Assert.Equal(1, first.GetProperty("requiredApprovals").GetInt32());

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
    public Task Approve_Decides() => AssertDecidesAsync("approve", RefundAction.Approve, RefundRequestStatus.Approved);

    [Fact]
    public Task Reject_Decides() => AssertDecidesAsync("reject", RefundAction.Reject, RefundRequestStatus.Rejected);

    private async Task AssertDecidesAsync(string action, RefundAction expectedAction, RefundRequestStatus expected)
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
        Assert.Equal(TestApiKeys.AcmeApproverPerson, root.GetProperty("decidedBy").GetString());
        Assert.Equal(Now, root.GetProperty("decidedAt").GetDateTimeOffset());
        Assert.Equal(450.00m, root.GetProperty("amount").GetDecimal());
        Assert.Equal(1, root.GetProperty("requiredApprovals").GetInt32());

        Assert.Equal(
            new RefundDecisionCommand(request.Id, Acme, expectedAction, TestApiKeys.AcmeApproverPerson, TestApiKeys.AcmeApproverName, Now),
            Assert.Single(store.DecideCalls));
        Assert.Equal(expected, Assert.Single(store.Decisions).ResultingStatus);

        var line = Assert.Single(logs.Lines, line => line.Contains("Refund request", StringComparison.Ordinal));
        Assert.Contains(request.Id.ToString(), line);
        Assert.Contains(Acme, line);
        Assert.Contains(expectedAction.ToString(), line);
        Assert.Contains(expected.ToString(), line);
        Assert.Contains(TestApiKeys.AcmeApproverName, line);
        Assert.DoesNotContain(Reason, logs.AllText);
        Assert.DoesNotContain("450", logs.AllText);
    }

    [Theory]
    [InlineData("approve", RefundRequestStatus.Approved)]
    [InlineData("reject", RefundRequestStatus.Rejected)]
    public async Task Decide_RecordsApproverAsDecidedBy(string action, RefundRequestStatus expected)
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);

        using var response = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/{action}", TestApiKeys.AcmeSecondApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(TestApiKeys.AcmeSecondApproverPerson, document.RootElement.GetProperty("decidedBy").GetString());
        Assert.NotEqual(TestApiKeys.AcmeSecondApproverName, TestApiKeys.AcmeSecondApproverPerson);

        // The stored row names the person; the key name goes only to the audit entry.
        var stored = store.Get(request.Id);
        Assert.Equal((expected, TestApiKeys.AcmeSecondApproverPerson), (stored.Status, stored.DecidedBy));
        var call = Assert.Single(store.DecideCalls);
        Assert.Equal((TestApiKeys.AcmeSecondApproverPerson, TestApiKeys.AcmeSecondApproverName), (call.Approver, call.KeyName));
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
    [InlineData("approve", RefundRequestStatus.Executed)]
    [InlineData("reject", RefundRequestStatus.Executed)]
    [InlineData("approve", RefundRequestStatus.Failed)]
    [InlineData("reject", RefundRequestStatus.Failed)]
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
    public async Task TwoApprovals_FirstApproval_StaysPendingWithApprover()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var logs = new CapturingLoggerProvider();
        using var client = CreateClient(store, loggerProvider: logs, settings: AcmeUsdThreshold);

        using var response = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/approve", TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var root = document.RootElement;
        Assert.Equal("Pending", root.GetProperty("status").GetString());
        Assert.Equal([TestApiKeys.AcmeApproverPerson], root.GetProperty("approvedBy").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(2, root.GetProperty("requiredApprovals").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("decidedBy").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("decidedAt").ValueKind);
        Assert.Equal(RefundRequestStatus.Pending, Assert.Single(store.Decisions).ResultingStatus);

        var line = Assert.Single(logs.Lines, line => line.Contains("Refund request", StringComparison.Ordinal));
        Assert.Contains("awaiting_second_approval", line);
        Assert.Contains(TestApiKeys.AcmeApproverName, line);
        Assert.DoesNotContain(Reason, logs.AllText);
        Assert.DoesNotContain("450", logs.AllText);
    }

    [Fact]
    public async Task TwoApprovals_SameApproverAgain_Gets409()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var logs = new CapturingLoggerProvider();
        using var client = CreateClient(store, loggerProvider: logs, settings: AcmeUsdThreshold);
        var path = $"{RefundRequestEndpoints.Path}/{request.Id}/approve";

        using var first = await SendAsync(client, "POST", path, TestApiKeys.AcmeApprover);
        using var second = await SendAsync(client, "POST", path, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("application/problem+json", second.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await second.Content.ReadAsStringAsync(Ct));
        Assert.Equal(RefundRequestEndpoints.SameApproverTitle, document.RootElement.GetProperty("title").GetString());
        Assert.Equal("A second, different approver must approve this refund request.", RefundRequestEndpoints.SameApproverTitle);

        // Only the first approval was applied; the request still waits for a different approver.
        Assert.Single(store.Decisions);
        Assert.Equal(RefundRequestStatus.Pending, store.Get(request.Id).Status);
        Assert.Contains(logs.Lines, line => line.Contains("same_approver", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TwoApprovals_DifferentApprover_Approves()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store, settings: AcmeUsdThreshold);
        var path = $"{RefundRequestEndpoints.Path}/{request.Id}/approve";

        using var first = await SendAsync(client, "POST", path, TestApiKeys.AcmeApprover);
        using var second = await SendAsync(client, "POST", path, TestApiKeys.AcmeSecondApprover);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var document = JsonDocument.Parse(await second.Content.ReadAsStringAsync(Ct));
        var root = document.RootElement;
        Assert.Equal("Approved", root.GetProperty("status").GetString());
        Assert.Equal(TestApiKeys.AcmeSecondApproverPerson, root.GetProperty("decidedBy").GetString());
        Assert.Equal(Now, root.GetProperty("decidedAt").GetDateTimeOffset());
        Assert.Equal(
            [TestApiKeys.AcmeApproverPerson, TestApiKeys.AcmeSecondApproverPerson],
            root.GetProperty("approvedBy").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(2, root.GetProperty("requiredApprovals").GetInt32());
        Assert.Equal(
            [(TestApiKeys.AcmeApproverName, RefundRequestStatus.Pending), (TestApiKeys.AcmeSecondApproverName, RefundRequestStatus.Approved)],
            store.Decisions.Select(decision => (decision.Command.KeyName, decision.ResultingStatus)));

        // A third approval, by anyone, finds the request decided.
        using var third = await SendAsync(client, "POST", path, TestApiKeys.AcmeApprover);
        Assert.Equal(HttpStatusCode.Conflict, third.StatusCode);
    }

    [Theory]
    [InlineData(TestApiKeys.AcmeApprover)]
    [InlineData(TestApiKeys.AcmeSecondApprover)]
    public async Task TwoApprovals_RejectAfterFirstApproval_Rejects(string rejectingKey)
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store, settings: AcmeUsdThreshold);
        var path = $"{RefundRequestEndpoints.Path}/{request.Id}";

        using var approve = await SendAsync(client, "POST", $"{path}/approve", TestApiKeys.AcmeApprover);
        using var reject = await SendAsync(client, "POST", $"{path}/reject", rejectingKey);
        using var lateApprove = await SendAsync(client, "POST", $"{path}/approve", TestApiKeys.AcmeSecondApprover);

        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        Assert.Equal(HttpStatusCode.OK, reject.StatusCode);
        using (var document = JsonDocument.Parse(await reject.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal("Rejected", document.RootElement.GetProperty("status").GetString());
        }

        Assert.Equal(HttpStatusCode.Conflict, lateApprove.StatusCode);
        using (var document = JsonDocument.Parse(await lateApprove.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal(RefundRequestEndpoints.AlreadyDecidedTitle, document.RootElement.GetProperty("title").GetString());
        }

        Assert.Equal(RefundRequestStatus.Rejected, store.Get(request.Id).Status);
        Assert.Equal(2, store.Decisions.Count);
    }

    [Fact]
    public async Task Threshold_AtOrBelow_OneApprovalApproves()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store, settings: [new("Refunds:SecondApprovalThresholds:acme:USD", "450.00")]);

        using var response = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/approve", TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Approved", document.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, document.RootElement.GetProperty("requiredApprovals").GetInt32());
    }

    [Fact]
    public async Task List_IncludesApprovedByAndRequiredApprovals()
    {
        var awaiting = Request(orderId: "ord-awaiting", approvedBy: [TestApiKeys.AcmeApproverPerson]);
        var small = Request(created: Created.AddHours(1), orderId: "ord-small", amount: 100m);
        var euro = Request(created: Created.AddHours(2), orderId: "ord-euro", currency: "EUR");
        var store = new FakeRefundRequestStore().Add(Acme, awaiting).Add(Acme, small).Add(Acme, euro);
        using var client = CreateClient(store, settings: AcmeUsdThreshold);

        using var response = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal([awaiting.Id, small.Id, euro.Id], items.Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(
            [[TestApiKeys.AcmeApproverPerson], [], []],
            items.Select(item => item.GetProperty("approvedBy").EnumerateArray().Select(name => name.GetString()).ToArray()));
        // 450 USD is above the 400 USD threshold, 100 USD is not, and EUR has no threshold for acme: fail closed.
        Assert.Equal([2, 1, 2], items.Select(item => item.GetProperty("requiredApprovals").GetInt32()));
    }

    [Fact]
    public async Task Clawback_NeedsTwoDifferentApprovers()
    {
        // No thresholds are configured: a refund would need one approval, a clawback always needs two.
        var request = Request(orderId: "ord-1008", amount: 250.00m, currency: "EUR", kind: RefundRequestKind.Clawback);
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);
        var path = $"{RefundRequestEndpoints.Path}/{request.Id}/approve";

        using var first = await SendAsync(client, "POST", path, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using (var document = JsonDocument.Parse(await first.Content.ReadAsStringAsync(Ct)))
        {
            var root = document.RootElement;
            Assert.Equal("Pending", root.GetProperty("status").GetString());
            Assert.Equal("clawback", root.GetProperty("kind").GetString());
            Assert.Equal(2, root.GetProperty("requiredApprovals").GetInt32());
            Assert.Equal([TestApiKeys.AcmeApproverPerson], root.GetProperty("approvedBy").EnumerateArray().Select(item => item.GetString()));
        }

        using var same = await SendAsync(client, "POST", path, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.Conflict, same.StatusCode);
        using (var document = JsonDocument.Parse(await same.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal(RefundRequestEndpoints.SameApproverTitle, document.RootElement.GetProperty("title").GetString());
        }

        Assert.Equal(RefundRequestStatus.Pending, store.Get(request.Id).Status);

        using var second = await SendAsync(client, "POST", path, TestApiKeys.AcmeSecondApprover);

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using (var document = JsonDocument.Parse(await second.Content.ReadAsStringAsync(Ct)))
        {
            var root = document.RootElement;
            Assert.Equal("Approved", root.GetProperty("status").GetString());
            Assert.Equal("clawback", root.GetProperty("kind").GetString());
            Assert.Equal(TestApiKeys.AcmeSecondApproverPerson, root.GetProperty("decidedBy").GetString());
            Assert.Equal(
                [TestApiKeys.AcmeApproverPerson, TestApiKeys.AcmeSecondApproverPerson],
                root.GetProperty("approvedBy").EnumerateArray().Select(item => item.GetString()));
        }

        Assert.Equal(
            [RefundRequestStatus.Pending, RefundRequestStatus.Approved],
            store.Decisions.Select(decision => decision.ResultingStatus));
    }

    [Fact]
    public async Task Clawback_BelowTheThreshold_StillNeedsTwoApprovers()
    {
        // 250 EUR is below a 1000 EUR threshold: a refund would be approved at once.
        var clawback = Request(orderId: "ord-1008", amount: 250.00m, currency: "EUR", kind: RefundRequestKind.Clawback);
        var refund = Request(orderId: "ord-1003", amount: 250.00m, currency: "EUR");
        var store = new FakeRefundRequestStore().Add(Acme, clawback).Add(Acme, refund);
        using var client = CreateClient(store, settings: [new("Refunds:SecondApprovalThresholds:acme:EUR", "1000")]);

        using var clawbackResponse = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{clawback.Id}/approve", TestApiKeys.AcmeApprover);
        using var refundResponse = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{refund.Id}/approve", TestApiKeys.AcmeApprover);

        Assert.Equal(RefundRequestStatus.Pending, store.Get(clawback.Id).Status);
        Assert.Equal(RefundRequestStatus.Approved, store.Get(refund.Id).Status);
        using var document = JsonDocument.Parse(await clawbackResponse.Content.ReadAsStringAsync(Ct));
        Assert.Equal(2, document.RootElement.GetProperty("requiredApprovals").GetInt32());
    }

    [Fact]
    public async Task List_IncludesKind()
    {
        var refund = Request(orderId: "ord-1001");
        var clawback = Request(created: Created.AddHours(1), orderId: "ord-1008", amount: 250.00m, currency: "EUR", kind: RefundRequestKind.Clawback);
        var store = new FakeRefundRequestStore().Add(Acme, refund).Add(Acme, clawback);
        using var client = CreateClient(store);

        using var response = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal([refund.Id, clawback.Id], items.Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(["refund", "clawback"], items.Select(item => item.GetProperty("kind").GetString()));
        // No thresholds: the refund needs one approver, the clawback two.
        Assert.Equal([1, 2], items.Select(item => item.GetProperty("requiredApprovals").GetInt32()));
    }

    [Theory]
    [InlineData("Refunds:SecondApprovalThresholds:ACME:USD", "400")]
    [InlineData("Refunds:SecondApprovalThresholds:acme:usd", "400")]
    [InlineData("Refunds:SecondApprovalThresholds:acme:USD", "0")]
    [InlineData("Refunds:RateLimit:PermitLimit", "0")]
    [InlineData("Refunds:RateLimit:Window", "02:00:00")]
    public void Startup_InvalidRefundsConfig_Fails(string setting, string value)
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting(setting, value));

        StartupAssert.Fails(factory);

        var exception = StartupAssert.OptionsValidationFails<RefundOptions>(
            (services, configuration) => services.AddRefundRequests(configuration),
            [new(setting, value)]);
        Assert.Contains(setting.Contains("RateLimit", StringComparison.Ordinal) ? setting : setting[..setting.LastIndexOf(':')], exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RateLimit_ThirdRequestInWindow_Gets429WithoutCallingStore()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store, settings: RateLimitOfTwo);

        using var list = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);
        using var approve = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/approve", TestApiKeys.AcmeApprover);
        using var limitedList = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);
        using var limitedReject = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/reject", TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limitedList.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limitedReject.StatusCode);
        Assert.Single(store.ListCalls);
        Assert.Single(store.DecideCalls);
        Assert.Equal(RefundRequestStatus.Approved, store.Get(request.Id).Status);
    }

    [Fact]
    public async Task RateLimit_IsPerKey()
    {
        var store = new FakeRefundRequestStore();
        using var client = CreateClient(store, settings: RateLimitOfTwo);

        for (var i = 0; i < 2; i++)
        {
            using var allowed = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }

        using var limited = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);
        using var sameTenantOtherKey = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeSecondApprover);
        using var otherTenant = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.OtherApprover);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(HttpStatusCode.OK, sameTenantOtherKey.StatusCode);
        Assert.Equal(HttpStatusCode.OK, otherTenant.StatusCode);
    }

    [Fact]
    public async Task RateLimit_RejectedKeysDoNotUseAnyBudget()
    {
        var store = new FakeRefundRequestStore();
        using var client = CreateClient(store, settings: RateLimitOfTwo);
        var path = $"{RefundRequestEndpoints.Path}/{Guid.CreateVersion7()}/approve";

        foreach (var key in new string?[] { null, "sp_unknown-key", TestApiKeys.AcmeApprover[..^1] + "x", TestApiKeys.Acme, TestApiKeys.Acme, TestApiKeys.Other })
        {
            using var list = await SendAsync(client, "GET", RefundRequestEndpoints.Path, key);
            using var approve = await SendAsync(client, "POST", path, key);
            var expected = key is TestApiKeys.Acme or TestApiKeys.Other ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized;
            Assert.Equal(expected, list.StatusCode);
            Assert.Equal(expected, approve.StatusCode);
        }

        using var first = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);
        using var second = await SendAsync(client, "POST", path, TestApiKeys.AcmeApprover);
        using var third = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Single(store.ListCalls);
        Assert.Single(store.DecideCalls);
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

    [Fact]
    public void Options_DefaultRateLimitIs60PerMinute()
    {
        var rateLimit = _factory.Services.GetRequiredService<IOptions<RefundOptions>>().Value.RateLimit;

        Assert.Equal((60, TimeSpan.FromMinutes(1)), (rateLimit.PermitLimit, rateLimit.Window));
    }

    private static KeyValuePair<string, string?>[] AcmeUsdThreshold => [new("Refunds:SecondApprovalThresholds:acme:USD", "400")];

    private static KeyValuePair<string, string?>[] RateLimitOfTwo => [new("Refunds:RateLimit:PermitLimit", "2")];

    private HttpClient CreateClient(
        FakeRefundRequestStore store,
        TimeSpan? dependencyTimeout = null,
        ILoggerProvider? loggerProvider = null,
        IEnumerable<KeyValuePair<string, string?>>? settings = null)
    {
        var factory = _factory.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings ?? [])
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(services =>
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
            });
        });
        var client = factory.CreateClient();
        // The fake applies the same thresholds as the app.
        store.Policy = factory.Services.GetRequiredService<RefundApprovalPolicy>();
        return client;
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
        string? decidedBy = null,
        decimal amount = 450.00m,
        string currency = "USD",
        string[]? approvedBy = null,
        RefundRequestKind kind = RefundRequestKind.Refund) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), "usr-1001", orderId, ["pay-1001"], amount, currency, Reason, status,
            kind, created ?? Created, decidedAt, decidedBy, approvedBy ?? []);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
