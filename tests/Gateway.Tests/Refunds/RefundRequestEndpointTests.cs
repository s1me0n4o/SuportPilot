using System.Diagnostics;
using System.Net;
using System.Text;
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
            ["id", "ticketId", "requesterId", "orderId", "paymentIds", "amount", "approvedAmount", "refundedAmount", "reservedAmount", "remainingAmount", "currency", "reason", "status", "kind", "createdAt", "decidedAt", "decidedBy", "approvedBy", "requiredApprovals"],
            first.EnumerateObject().Select(property => property.Name));
        Assert.Equal(older.TicketId, first.GetProperty("ticketId").GetGuid());
        Assert.Equal("usr-1001", first.GetProperty("requesterId").GetString());
        Assert.Equal("ord-older", first.GetProperty("orderId").GetString());
        Assert.Equal(["pay-1001"], first.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(450.00m, first.GetProperty("amount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("approvedAmount").ValueKind);
        Assert.Equal(0m, first.GetProperty("refundedAmount").GetDecimal());
        Assert.Equal(0m, first.GetProperty("reservedAmount").GetDecimal());
        Assert.Equal(450.00m, first.GetProperty("remainingAmount").GetDecimal());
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
            new RefundDecisionCommand(request.Id, Acme, expectedAction, TestApiKeys.AcmeApproverPerson, TestApiKeys.AcmeApproverName, Now, null),
            Assert.Single(store.DecideCalls));
        Assert.Equal(expected, Assert.Single(store.Decisions).ResultingStatus);

        var line = Assert.Single(logs.Lines, line => line.Contains("Refund request", StringComparison.Ordinal));
        Assert.Contains(request.Id.ToString(), line);
        Assert.Contains(Acme, line);
        Assert.Contains(expectedAction.ToString(), line);
        Assert.Contains(expected.ToString(), line);
        Assert.Contains(TestApiKeys.AcmeApproverName, line);
        Assert.DoesNotContain(Reason, logs.AllText);
        LogAssert.DoesNotContainNumber("450", logs.AllText);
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
        LogAssert.DoesNotContainNumber("450", logs.AllText);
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

    [Fact]
    public async Task Approve_PartialAmount_RecordsApprovedAmount()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var logs = new CapturingLoggerProvider();
        using var client = CreateClient(store, loggerProvider: logs);

        using var response = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 225.00}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = await ReadJsonAsync(response);
        Assert.Equal("Approved", root.GetProperty("status").GetString());
        Assert.Equal(450.00m, root.GetProperty("amount").GetDecimal());
        Assert.Equal(225.00m, root.GetProperty("approvedAmount").GetDecimal());
        Assert.Equal(1, root.GetProperty("requiredApprovals").GetInt32());
        Assert.Equal(225.00m, Assert.Single(store.DecideCalls).Amount);
        Assert.Equal((RefundRequestStatus.Approved, 225.00m), (store.Get(request.Id).Status, store.Get(request.Id).ApprovedAmount));
        // The amount is never logged.
        LogAssert.DoesNotContainNumber("225", logs.AllText);
        LogAssert.DoesNotContainNumber("450", logs.AllText);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"amount": 450.00}""")]
    [InlineData("""{"amount": 450}""")]
    [InlineData(" { } ")]
    public async Task Approve_NoBody_ApprovesFullAmount(string? json)
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);

        using var response = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, json);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = await ReadJsonAsync(response);
        Assert.Equal("Approved", root.GetProperty("status").GetString());
        Assert.Equal(root.GetProperty("amount").GetDecimal(), root.GetProperty("approvedAmount").GetDecimal());
        Assert.Equal(450.00m, store.Get(request.Id).ApprovedAmount);
    }

    [Fact]
    public async Task Approve_EmptyBodyWithoutContentType_ApprovesFullAmount()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);

        using var response = await SendAsync(
            client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/approve", TestApiKeys.AcmeApprover, new ByteArrayContent([]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Assert.Single(store.DecideCalls).Amount);
        Assert.Equal(450.00m, store.Get(request.Id).ApprovedAmount);
    }

    [Theory]
    [InlineData("""{"amount": 0}""")]
    [InlineData("""{"amount": 0.00}""")]
    [InlineData("""{"amount": -1}""")]
    [InlineData("""{"amount": 225.001}""")]
    [InlineData("""{"amount": 0.001}""")]
    [InlineData("""{"amount": 225.0001}""")]
    [InlineData("""{"amount": 225.00100}""")]
    [InlineData("""{"amount": "225"}""")]
    [InlineData("""{"amount": null}""")]
    [InlineData("""{"amount": true}""")]
    [InlineData("""{"amount": {}}""")]
    [InlineData("""{"amount": [225]}""")]
    [InlineData("""{"amount": 1e400}""")]
    [InlineData("""{"amount": 1, "currency": "USD"}""")]
    [InlineData("""{"Amount": 225}""")]
    [InlineData("""{"amount": 225, "amount": 100}""")]
    [InlineData("""[]""")]
    [InlineData("""225""")]
    [InlineData("""null""")]
    [InlineData("""{"amount": 225""")]
    [InlineData("""not json""")]
    [InlineData("""{"amount": 225} {}""")]
    public async Task Approve_InvalidAmountBody_400(string json)
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);

        using var response = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var root = await ReadJsonAsync(response);
        Assert.Equal(["amount"], root.GetProperty("errors").EnumerateObject().Select(property => property.Name));
        Assert.Empty(store.DecideCalls);
        Assert.Equal(RefundRequestStatus.Pending, store.Get(request.Id).Status);
    }

    [Theory]
    [InlineData("450.01")]
    [InlineData("1000")]
    [InlineData("9999999999999.99")]
    public async Task Approve_AmountAboveRequested_400(string amount)
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var logs = new CapturingLoggerProvider();
        using var client = CreateClient(store, loggerProvider: logs);

        using var response = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, $$"""{"amount": {{amount}}}""");

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, RefundRequestEndpoints.AmountTooHighTitle);
        Assert.Equal(
            "The approved amount must be more than zero and at most the requested amount.", RefundRequestEndpoints.AmountTooHighTitle);
        Assert.Single(store.DecideCalls);
        Assert.Empty(store.Decisions);
        Assert.Equal(RefundRequestStatus.Pending, store.Get(request.Id).Status);
        Assert.Contains(logs.Lines, line => line.Contains("amount_too_high", StringComparison.Ordinal));
        Assert.DoesNotContain(amount, logs.AllText);
    }

    [Fact]
    public async Task Approve_BodyTooLarge_413()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);
        var json = $$"""{"amount": 225.00{{new string(' ', RefundRequestEndpoints.MaxApproveBodySize)}}}""";
        Assert.Equal(1024, RefundRequestEndpoints.MaxApproveBodySize);

        // With a Content-Length, and streamed without one.
        using var declared = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, json);
        using var streamed = await SendAsync(
            client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/approve", TestApiKeys.AcmeApprover,
            new UnknownLengthContent(Encoding.UTF8.GetBytes(json)));

        await AssertProblemAsync(declared, HttpStatusCode.RequestEntityTooLarge, RequestBodySizeLimitMiddleware.TooLargeTitle);
        await AssertProblemAsync(streamed, HttpStatusCode.RequestEntityTooLarge, RequestBodySizeLimitMiddleware.TooLargeTitle);
        Assert.Empty(store.DecideCalls);

        // A body of exactly the limit is accepted.
        var padded = """{"amount": 225.00}""";
        padded = padded[..^1] + new string(' ', RefundRequestEndpoints.MaxApproveBodySize - padded.Length) + "}";
        Assert.Equal(RefundRequestEndpoints.MaxApproveBodySize, Encoding.UTF8.GetByteCount(padded));
        using var atLimit = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, padded);
        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("application/xml")]
    public async Task Approve_NonJsonContentType_415(string mediaType)
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);

        using var response = await SendAsync(
            client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/approve", TestApiKeys.AcmeApprover,
            new StringContent("""{"amount": 225.00}""", Encoding.UTF8, mediaType));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Empty(store.DecideCalls);
    }

    [Fact]
    public async Task Approve_InvalidBody_AuthenticationAndRateLimitComeFirst()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store, settings: RateLimitOfTwo);

        using var noKey = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/approve", null, Json("[]"));
        using var wrongRole = await ApproveAsync(client, request.Id, TestApiKeys.Acme, "[]");
        using var first = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, "[]");
        using var second = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, "[]");
        using var limited = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, "[]");

        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, wrongRole.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Empty(store.DecideCalls);
    }

    [Fact]
    public async Task TwoApprovers_MustApproveSameAmount()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var logs = new CapturingLoggerProvider();
        using var client = CreateClient(store, loggerProvider: logs, settings: AcmeUsdThreshold);

        using var first = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 300.00}""");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var pending = await ReadJsonAsync(first);
        Assert.Equal("Pending", pending.GetProperty("status").GetString());
        Assert.Equal(300.00m, pending.GetProperty("approvedAmount").GetDecimal());
        Assert.Equal(450.00m, pending.GetProperty("amount").GetDecimal());
        Assert.Equal(2, pending.GetProperty("requiredApprovals").GetInt32());

        // The list shows the first approval's amount too.
        using (var list = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeSecondApprover))
        {
            var item = Assert.Single((await ReadJsonAsync(list)).GetProperty("items").EnumerateArray());
            Assert.Equal(300.00m, item.GetProperty("approvedAmount").GetDecimal());
        }

        // An omitted amount is the full amount, and 250.00 is another amount: both get 409 and change nothing.
        foreach (var json in new string?[] { null, "{}", """{"amount": 250.00}""", """{"amount": 300.01}""" })
        {
            using var differs = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover, json);
            await AssertProblemAsync(differs, HttpStatusCode.Conflict, RefundRequestEndpoints.AmountDiffersTitle);
        }

        Assert.Equal(
            "Every approval must approve the same amount. Approve the amount of the first approval, or reject the request.",
            RefundRequestEndpoints.AmountDiffersTitle);
        Assert.Single(store.Decisions);
        Assert.Equal((RefundRequestStatus.Pending, 300.00m), (store.Get(request.Id).Status, store.Get(request.Id).ApprovedAmount));
        Assert.Contains(logs.Lines, line => line.Contains("amount_differs", StringComparison.Ordinal));
        LogAssert.DoesNotContainNumber("300", logs.AllText);
        LogAssert.DoesNotContainNumber("250", logs.AllText);

        using var same = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover, """{"amount": 300}""");

        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        var approved = await ReadJsonAsync(same);
        Assert.Equal("Approved", approved.GetProperty("status").GetString());
        Assert.Equal(300.00m, approved.GetProperty("approvedAmount").GetDecimal());
        Assert.Equal(
            [TestApiKeys.AcmeApproverPerson, TestApiKeys.AcmeSecondApproverPerson],
            approved.GetProperty("approvedBy").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(300.00m, store.Get(request.Id).ApprovedAmount);
        Assert.Equal(2, store.Decisions.Count);
    }

    [Fact]
    public async Task TwoApprovers_FullFirstApproval_SecondWithoutBodyApproves()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store, settings: AcmeUsdThreshold);

        using var first = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover);
        using var partial = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover, """{"amount": 225.00}""");
        using var second = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover);

        Assert.Equal(450.00m, (await ReadJsonAsync(first)).GetProperty("approvedAmount").GetDecimal());
        await AssertProblemAsync(partial, HttpStatusCode.Conflict, RefundRequestEndpoints.AmountDiffersTitle);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(450.00m, (await ReadJsonAsync(second)).GetProperty("approvedAmount").GetDecimal());
    }

    [Fact]
    public async Task TwoApprovers_SameApproverWithAnotherAmount_IsSameApprover()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store, settings: AcmeUsdThreshold);

        using var first = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 300.00}""");
        using var again = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 250.00}""");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await AssertProblemAsync(again, HttpStatusCode.Conflict, RefundRequestEndpoints.SameApproverTitle);
        Assert.Single(store.Decisions);
    }

    [Fact]
    public async Task PartialApproval_DoesNotLowerRequiredApprovals()
    {
        // 450.00 USD is above the 400 USD threshold; approving 100.00 of it still needs two approvers.
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store, settings: AcmeUsdThreshold);

        using var first = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 100.00}""");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var root = await ReadJsonAsync(first);
        Assert.Equal("Pending", root.GetProperty("status").GetString());
        Assert.Equal(2, root.GetProperty("requiredApprovals").GetInt32());
        Assert.Equal(100.00m, root.GetProperty("approvedAmount").GetDecimal());

        using var second = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover, """{"amount": 100.00}""");
        Assert.Equal("Approved", (await ReadJsonAsync(second)).GetProperty("status").GetString());
        Assert.Equal(100.00m, store.Get(request.Id).ApprovedAmount);
    }

    [Fact]
    public async Task Clawback_PartialAmount_NeedsTwoApprovers()
    {
        var request = Request(orderId: "ord-1008", amount: 250.00m, currency: "EUR", kind: RefundRequestKind.Clawback);
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store, settings: [new("Refunds:SecondApprovalThresholds:acme:EUR", "1000")]);

        using var first = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 100.00}""");

        var pending = await ReadJsonAsync(first);
        Assert.Equal(("Pending", 2, 100.00m), (
            pending.GetProperty("status").GetString(),
            pending.GetProperty("requiredApprovals").GetInt32(),
            pending.GetProperty("approvedAmount").GetDecimal()));

        using var differs = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover);
        await AssertProblemAsync(differs, HttpStatusCode.Conflict, RefundRequestEndpoints.AmountDiffersTitle);

        using var second = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover, """{"amount": 100.00}""");
        var approved = await ReadJsonAsync(second);
        Assert.Equal(("Approved", "clawback", 100.00m), (
            approved.GetProperty("status").GetString(),
            approved.GetProperty("kind").GetString(),
            approved.GetProperty("approvedAmount").GetDecimal()));
    }

    [Fact]
    public async Task Approve_UnknownIdWithAmount_404()
    {
        var otherTenants = Request();
        var store = new FakeRefundRequestStore().Add(Other, otherTenants);
        using var client = CreateClient(store);

        // A valid amount, and one above the other tenant's amount: neither reveals the request.
        foreach (var json in new[] { """{"amount": 225.00}""", """{"amount": 9999.00}""" })
        {
            using var unknown = await ApproveAsync(client, Guid.CreateVersion7(), TestApiKeys.AcmeApprover, json);
            using var foreign = await ApproveAsync(client, otherTenants.Id, TestApiKeys.AcmeApprover, json);

            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal(string.Empty, await unknown.Content.ReadAsStringAsync(Ct));
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            Assert.Equal(string.Empty, await foreign.Content.ReadAsStringAsync(Ct));
        }

        Assert.Empty(store.Decisions);
        Assert.Equal(RefundRequestStatus.Pending, store.Get(otherTenants.Id).Status);
    }

    [Theory]
    [InlineData("""{"amount": 225.00}""", "application/json")]
    [InlineData("""{"amount": -1}""", "application/json")]
    [InlineData("not json", "text/plain")]
    public async Task Reject_WithBody_IgnoresBody(string body, string mediaType)
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);

        using var response = await SendAsync(
            client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/reject", TestApiKeys.AcmeApprover,
            new StringContent(body, Encoding.UTF8, mediaType));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = await ReadJsonAsync(response);
        Assert.Equal("Rejected", root.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("approvedAmount").ValueKind);
        Assert.Null(Assert.Single(store.DecideCalls).Amount);
        Assert.Equal(RefundRequestStatus.Rejected, store.Get(request.Id).Status);
    }

    [Fact]
    public async Task Approve_PartialAmount_StoreFailure_Gets503()
    {
        var logs = new CapturingLoggerProvider();
        var store = new FakeRefundRequestStore { ExceptionToThrow = new InvalidOperationException(SecretDetail) }.Add(Acme, Request());
        using var client = CreateClient(store, loggerProvider: logs);

        using var response = await ApproveAsync(client, Guid.CreateVersion7(), TestApiKeys.AcmeApprover, """{"amount": 225.00}""");

        await AssertUnavailableAsync(response);
        Assert.Equal(225.00m, Assert.Single(store.DecideCalls).Amount);
        Assert.DoesNotContain(SecretDetail, logs.AllText);
        LogAssert.DoesNotContainNumber("225", logs.AllText);
    }

    [Theory]
    [InlineData(RefundAction.Reject, "225.00")]
    [InlineData(RefundAction.Approve, "0")]
    [InlineData(RefundAction.Approve, "-5")]
    [InlineData(RefundAction.Approve, "225.001")]
    public async Task FakeStore_InvalidAmount_Throws(RefundAction action, string amount)
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var command = new RefundDecisionCommand(
            request.Id, Acme, action, "jane", "jane-key", Now, decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture));

        await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(command, Ct));

        Assert.Equal(RefundRequestStatus.Pending, store.Get(request.Id).Status);
        Assert.Empty(store.Decisions);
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

    private const string TicketSubject = "Refund for ord-1001";
    private const string TicketBody = "The freelancer missed the deadline.\n<script>alert(1)</script>";

    private static string TicketPath(Guid id) => $"{RefundRequestEndpoints.Path}/{id}/ticket";

    private static RefundTicketView Ticket(RefundRequestView request) =>
        new(request.TicketId, request.RequesterId, TicketSubject, TicketBody, Created.AddMinutes(-5));

    [Fact]
    public async Task GetTicket_ReturnsTheRequestsTicketText()
    {
        // A decided request's ticket is readable too.
        var request = Request(status: RefundRequestStatus.Approved, decidedAt: Now, decidedBy: "someone");
        var store = new FakeRefundRequestStore().Add(Acme, request).AddTicket(request.Id, Ticket(request));
        using var client = CreateClient(store);

        using var message = new HttpRequestMessage(HttpMethod.Get, $"{TicketPath(request.Id)}?tenantId={Other}");
        message.Headers.Add(ApiKeyAuthenticationHandler.HeaderName, TestApiKeys.AcmeApprover);
        message.Headers.Add("X-Tenant-Id", Other);
        using var response = await client.SendAsync(message, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var root = await ReadJsonAsync(response);
        Assert.Equal(
            ["ticketId", "requesterId", "subject", "body", "createdAt"],
            root.EnumerateObject().Select(property => property.Name));
        Assert.Equal(request.TicketId, root.GetProperty("ticketId").GetGuid());
        Assert.Equal("usr-1001", root.GetProperty("requesterId").GetString());
        Assert.Equal(TicketSubject, root.GetProperty("subject").GetString());
        Assert.Equal(TicketBody, root.GetProperty("body").GetString());
        Assert.Equal(Created.AddMinutes(-5), root.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal((request.Id, Acme), Assert.Single(store.TicketCalls));
    }

    [Fact]
    public async Task GetTicket_UnknownId_Returns404()
    {
        var store = new FakeRefundRequestStore();
        using var client = CreateClient(store);
        var id = Guid.CreateVersion7();

        using var response = await SendAsync(client, "GET", TicketPath(id), TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal((id, Acme), Assert.Single(store.TicketCalls));
    }

    [Fact]
    public async Task GetTicket_OtherTenantsRequest_Returns404()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Other, request).AddTicket(request.Id, Ticket(request));
        using var client = CreateClient(store);

        using var response = await SendAsync(client, "GET", TicketPath(request.Id), TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal((request.Id, Acme), Assert.Single(store.TicketCalls));

        // The owning tenant's approver reads it.
        using var own = await SendAsync(client, "GET", TicketPath(request.Id), TestApiKeys.OtherApprover);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("123")]
    public async Task GetTicket_NonGuidId_Gets404WithoutCallingStore(string id)
    {
        var store = new FakeRefundRequestStore();
        using var client = CreateClient(store);

        using var response = await SendAsync(client, "GET", $"{RefundRequestEndpoints.Path}/{id}/ticket", TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(store.TicketCalls);
    }

    [Fact]
    public async Task GetTicket_NoKey_Returns401()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request).AddTicket(request.Id, Ticket(request));
        using var client = CreateClient(store);

        foreach (var key in new string?[] { null, "", "sp_unknown-key", TestApiKeys.AcmeApprover[..^1] + "x" })
        {
            using var response = await SendAsync(client, "GET", TicketPath(request.Id), key);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        }

        Assert.Empty(store.TicketCalls);
    }

    [Fact]
    public async Task GetTicket_TicketsKey_Returns403()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request).AddTicket(request.Id, Ticket(request));
        using var client = CreateClient(store);

        using var response = await SendAsync(client, "GET", TicketPath(request.Id), TestApiKeys.Acme);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(store.TicketCalls);
    }

    [Fact]
    public async Task GetTicket_StoreThrows_Returns503WithoutTicketTextInLogs()
    {
        var logs = new CapturingLoggerProvider();
        var request = Request();
        var store = new FakeRefundRequestStore
        {
            ExceptionToThrow = new InvalidOperationException(SecretDetail + " " + TicketSubject + " " + TicketBody),
        }.Add(Acme, request).AddTicket(request.Id, Ticket(request));
        using var client = CreateClient(store, loggerProvider: logs);

        using var response = await SendAsync(client, "GET", TicketPath(request.Id), TestApiKeys.AcmeApprover);

        await AssertUnavailableAsync(response);
        await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, RefundRequestEndpoints.TicketUnavailableTitle);
        Assert.Equal("The ticket could not be read. Try again later.", RefundRequestEndpoints.TicketUnavailableTitle);
        var error = Assert.Single(logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal));
        Assert.Contains(request.Id.ToString(), error);
        Assert.Contains(Acme, error);
        Assert.Contains(typeof(InvalidOperationException).FullName!, error);
        Assert.DoesNotContain(SecretDetail, logs.AllText);
        Assert.DoesNotContain(TicketSubject, logs.AllText);
        Assert.DoesNotContain("The freelancer missed the deadline.", logs.AllText);
        Assert.DoesNotContain("<script>", logs.AllText);
    }

    [Fact]
    public async Task GetTicket_StoreTimesOut_Returns503()
    {
        var logs = new CapturingLoggerProvider();
        var request = Request();
        var store = new FakeRefundRequestStore { WaitUntilCancelled = true }.Add(Acme, request).AddTicket(request.Id, Ticket(request));
        using var client = CreateClient(store, TimeSpan.FromMilliseconds(200), logs);

        var stopwatch = Stopwatch.StartNew();
        using var response = await SendAsync(client, "GET", TicketPath(request.Id), TestApiKeys.AcmeApprover);
        stopwatch.Stop();

        await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, RefundRequestEndpoints.TicketUnavailableTitle);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"Took {stopwatch.Elapsed}.");
        Assert.True(store.ObservedCancellation);
        Assert.Contains(logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal)
            && line.Contains("CanceledException", StringComparison.Ordinal)
            && line.Contains(request.Id.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetTicket_CountsAgainstApproverRateLimit()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request).AddTicket(request.Id, Ticket(request));
        using var client = CreateClient(store, settings: RateLimitOfTwo);

        using var list = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);
        using var ticket = await SendAsync(client, "GET", TicketPath(request.Id), TestApiKeys.AcmeApprover);
        using var limited = await SendAsync(client, "GET", TicketPath(request.Id), TestApiKeys.AcmeApprover);
        using var otherKey = await SendAsync(client, "GET", TicketPath(request.Id), TestApiKeys.AcmeSecondApprover);

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ticket.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(HttpStatusCode.OK, otherKey.StatusCode);
        Assert.Equal(2, store.TicketCalls.Count);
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

    [Fact]
    public async Task List_ShowsRefundedAndRemainingAmounts()
    {
        var none = Request(created: Created, orderId: "ord-none");
        var partial = Request(created: Created.AddMinutes(1), orderId: "ord-partial");
        var full = Request(created: Created.AddMinutes(2), orderId: "ord-full");
        var unknown = Request(created: Created.AddMinutes(3), orderId: "ord-unknown");
        var store = new FakeRefundRequestStore().Add(Acme, none).Add(Acme, partial).Add(Acme, full).Add(Acme, unknown);
        var balances = new FakeRefundBalanceReader()
            .Set("ord-partial", new RefundBalance(225.00m, 225.00m))
            .Set("ord-full", new RefundBalance(450.00m, 0.00m))
            .Set("ord-unknown", null);
        using var client = CreateClient(store, balances: balances);

        using var response = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = (await ReadJsonAsync(response)).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal([none.Id, partial.Id, full.Id, unknown.Id], items.Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal((0m, 450.00m), Balance(items[0]));
        Assert.Equal((225.00m, 225.00m), Balance(items[1]));
        Assert.Equal((450.00m, 0.00m), Balance(items[2]));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (items[3].GetProperty("refundedAmount").ValueKind, items[3].GetProperty("remainingAmount").ValueKind));
        Assert.All(balances.Calls, call => Assert.Equal(Acme, call.TenantId));
    }

    [Fact]
    public async Task List_BalanceReadFails_StillListsWithUnknownAmounts()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var balances = new FakeRefundBalanceReader { ExceptionToThrow = new InvalidOperationException(SecretDetail) };
        var logs = new CapturingLoggerProvider();
        using var client = CreateClient(store, loggerProvider: logs, balances: balances);

        using var response = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = Assert.Single((await ReadJsonAsync(response)).GetProperty("items").EnumerateArray());
        Assert.Equal(request.Id, item.GetProperty("id").GetGuid());
        Assert.Equal(450.00m, item.GetProperty("amount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("refundedAmount").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("remainingAmount").ValueKind);
        Assert.Contains(logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal)
            && line.Contains(request.Id.ToString(), StringComparison.Ordinal)
            && line.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(SecretDetail, logs.AllText);
    }

    [Fact]
    public async Task List_RealMarketplace_ShowsTheLiveRefundedAmount()
    {
        // acme ord-1001 has one held payment, pay-1001, of 450.00 USD.
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        IServiceProvider? services = null;
        using var client = CreateClient(store, realMarketplace: true, onCreated: provider => services = provider);
        var writer = services!.GetRequiredService<SupportPilot.Marketplace.IMarketplaceRefundWriter>();

        Assert.Equal((0m, 450.00m), Balance(await ListSingleAsync(client)));

        await writer.RefundPaymentsAsync(Refund("key-1", 225.00m), Ct);
        Assert.Equal((225.00m, 225.00m), Balance(await ListSingleAsync(client)));

        await writer.RefundPaymentsAsync(Refund("key-2", 225.00m), Ct);
        Assert.Equal((450.00m, 0.00m), Balance(await ListSingleAsync(client)));
    }

    [Fact]
    public async Task Approve_AboveRemaining_409AndTheRemainingAmountApproves()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var balances = new FakeRefundBalanceReader().Set("ord-1001", new RefundBalance(225.00m, 225.00m));
        var logs = new CapturingLoggerProvider();
        using var client = CreateClient(store, loggerProvider: logs, balances: balances);

        // The full default and anything above 225.00 are refused, and nothing is written.
        foreach (var json in new string?[] { null, "{}", """{"amount": 450.00}""", """{"amount": 225.01}""" })
        {
            using var refused = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, json);
            await AssertExceedsRemainingAsync(refused, 225.00m);
        }

        Assert.Empty(store.Decisions);
        Assert.Equal(RefundRequestStatus.Pending, store.Get(request.Id).Status);
        Assert.Contains(logs.Lines, line => line.Contains(RefundRequestEndpoints.AmountExceedsRemainingCode, StringComparison.Ordinal));
        LogAssert.DoesNotContainNumber("225", logs.AllText);

        using var approved = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 225.00}""");

        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var root = await ReadJsonAsync(approved);
        Assert.Equal("Approved", root.GetProperty("status").GetString());
        Assert.Equal(225.00m, root.GetProperty("approvedAmount").GetDecimal());
        Assert.Equal((225.00m, 225.00m), Balance(root));
        Assert.Equal((RefundRequestStatus.Approved, 225.00m), (store.Get(request.Id).Status, store.Get(request.Id).ApprovedAmount));
        Assert.Single(store.Decisions);
    }

    [Fact]
    public async Task Approve_FullyRefundedOrder_CanOnlyBeRejected()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var balances = new FakeRefundBalanceReader().Set("ord-1001", new RefundBalance(450.00m, 0.00m));
        using var client = CreateClient(store, balances: balances);

        foreach (var json in new string?[] { null, """{"amount": 0.01}""" })
        {
            using var refused = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, json);
            await AssertExceedsRemainingAsync(refused, 0.00m);
        }

        Assert.Empty(store.Decisions);

        using var rejected = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/reject", TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        var root = await ReadJsonAsync(rejected);
        Assert.Equal("Rejected", root.GetProperty("status").GetString());
        Assert.Equal((450.00m, 0.00m), Balance(root));
        Assert.Equal(RefundRequestStatus.Rejected, store.Get(request.Id).Status);
    }

    [Fact]
    public async Task TwoApprovers_BothApproveTheRemainingAmount()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var balances = new FakeRefundBalanceReader().Set("ord-1001", new RefundBalance(150.00m, 300.00m));
        using var client = CreateClient(store, settings: AcmeUsdThreshold, balances: balances);

        // The threshold still applies to the proposed 450.00, so two approvers are needed.
        using (var full = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover))
        {
            await AssertExceedsRemainingAsync(full, 300.00m);
        }

        using var first = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 300.00}""");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("Pending", (await ReadJsonAsync(first)).GetProperty("status").GetString());

        using (var full = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover))
        {
            // The omitted amount (450.00) differs from the first approval's amount, which comes first.
            await AssertProblemAsync(full, HttpStatusCode.Conflict, RefundRequestEndpoints.AmountDiffersTitle);
        }

        using var second = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover, """{"amount": 300.00}""");

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var root = await ReadJsonAsync(second);
        Assert.Equal(("Approved", 300.00m), (root.GetProperty("status").GetString(), root.GetProperty("approvedAmount").GetDecimal()));
        Assert.Equal(2, store.Decisions.Count);
    }

    [Fact]
    public async Task TwoApprovers_RemainingShrinksAfterTheFirstApproval_SecondGets409()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var balances = new FakeRefundBalanceReader();
        using var client = CreateClient(store, settings: AcmeUsdThreshold, balances: balances);

        using var first = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        // Another request for the order was executed in between: only 225.00 is left.
        balances.Set("ord-1001", new RefundBalance(225.00m, 225.00m));
        foreach (var json in new string?[] { null, """{"amount": 450.00}""" })
        {
            using var refused = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover, json);
            await AssertExceedsRemainingAsync(refused, 225.00m);
        }

        Assert.Single(store.Decisions);
        Assert.Equal(RefundRequestStatus.Pending, store.Get(request.Id).Status);

        using var rejected = await SendAsync(
            client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/reject", TestApiKeys.AcmeSecondApprover);
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Equal(RefundRequestStatus.Rejected, store.Get(request.Id).Status);
    }

    [Fact]
    public async Task Approve_RealMarketplace_FullDefaultAfterAPartialRefund_409()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        IServiceProvider? services = null;
        using var client = CreateClient(store, realMarketplace: true, onCreated: provider => services = provider);
        await services!.GetRequiredService<SupportPilot.Marketplace.IMarketplaceRefundWriter>()
            .RefundPaymentsAsync(Refund("earlier", 225.00m), Ct);

        using (var full = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover))
        {
            await AssertExceedsRemainingAsync(full, 225.00m);
        }

        using var exact = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 225.00}""");

        Assert.Equal(HttpStatusCode.OK, exact.StatusCode);
        var root = await ReadJsonAsync(exact);
        Assert.Equal(("Approved", 225.00m), (root.GetProperty("status").GetString(), root.GetProperty("approvedAmount").GetDecimal()));
        Assert.Equal((225.00m, 225.00m), Balance(root));
    }

    [Fact]
    public async Task Approve_BalanceReadFailsOrUnknown_503AndWritesNothing()
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        var balances = new FakeRefundBalanceReader { ExceptionToThrow = new InvalidOperationException(SecretDetail) };
        var logs = new CapturingLoggerProvider();
        using var client = CreateClient(store, loggerProvider: logs, balances: balances);

        using (var failed = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 100.00}"""))
        {
            await AssertUnavailableAsync(failed);
        }

        balances.ExceptionToThrow = null;
        balances.Set("ord-1001", null);
        using (var unknown = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover))
        {
            await AssertUnavailableAsync(unknown);
        }

        Assert.Empty(store.Decisions);
        Assert.Equal(RefundRequestStatus.Pending, store.Get(request.Id).Status);
        Assert.DoesNotContain(SecretDetail, logs.AllText);

        // A reject does not need the balance.
        balances.ExceptionToThrow = new InvalidOperationException(SecretDetail);
        using var rejected = await SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{request.Id}/reject", TestApiKeys.AcmeApprover);
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await ReadJsonAsync(rejected)).GetProperty("remainingAmount").ValueKind);
        Assert.Equal(RefundRequestStatus.Rejected, store.Get(request.Id).Status);
    }

    [Fact]
    public async Task Approve_UnknownOrOtherTenantId_404WithoutReadingTheBalance()
    {
        var other = Request(orderId: "ord-other");
        var store = new FakeRefundRequestStore().Add(Other, other);
        var balances = new FakeRefundBalanceReader();
        using var client = CreateClient(store, balances: balances);

        foreach (var id in new[] { Guid.CreateVersion7(), other.Id })
        {
            using var response = await ApproveAsync(client, id, TestApiKeys.AcmeApprover, """{"amount": 1.00}""");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        }

        Assert.Empty(balances.Calls);
    }

    [Theory]
    [InlineData("225.000")]
    [InlineData("225.0")]
    [InlineData("225.00000")]
    [InlineData("225")]
    public async Task Approve_TrailingZeros_ApprovedWithTwoDecimals(string amount)
    {
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store);

        using var response = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, $$"""{"amount": {{amount}}}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"approvedAmount\":225.00,", await response.Content.ReadAsStringAsync(Ct));
        var stored = Assert.Single(store.DecideCalls).Amount;
        Assert.Equal("225.00", stored?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // An order of 450.00 USD with a 300 USD threshold.
    private static KeyValuePair<string, string?>[] AcmeUsdThreshold300 => [new("Refunds:SecondApprovalThresholds:acme:USD", "300")];

    [Fact]
    public async Task Threshold_SplitOrder_RemainderStillNeedsTwoApprovers()
    {
        // 200.00 of the 450.00 order was executed with two approvers; the 250.00 remainder alone is below the threshold,
        // but the order's total (200.00 + 250.00) is above it.
        var executed = Request(
            status: RefundRequestStatus.Executed, created: Created, decidedAt: Now, decidedBy: "john", approvedBy: ["jane", "john"],
            approvedAmount: 200.00m);
        var remainder = Request(created: Created.AddHours(1), amount: 250.00m);
        var store = new FakeRefundRequestStore().Add(Acme, executed).Add(Acme, remainder);
        var balances = new FakeRefundBalanceReader().Set("ord-1001", new RefundBalance(200.00m, 250.00m));
        using var client = CreateClient(store, settings: AcmeUsdThreshold300, balances: balances);

        var listed = await ListSingleAsync(client);
        Assert.Equal((remainder.Id, 2), (listed.GetProperty("id").GetGuid(), listed.GetProperty("requiredApprovals").GetInt32()));

        using var first = await ApproveAsync(client, remainder.Id, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var pending = await ReadJsonAsync(first);
        Assert.Equal(("Pending", 2), (pending.GetProperty("status").GetString(), pending.GetProperty("requiredApprovals").GetInt32()));

        using var second = await ApproveAsync(client, remainder.Id, TestApiKeys.AcmeSecondApprover);
        Assert.Equal("Approved", (await ReadJsonAsync(second)).GetProperty("status").GetString());
        Assert.Equal(2, store.Decisions.Count);
    }

    [Fact]
    public async Task Threshold_FirstRequestBelowTheThreshold_NeedsOneApprover()
    {
        var request = Request(amount: 250.00m);
        var store = new FakeRefundRequestStore().Add(Acme, request);
        using var client = CreateClient(store, settings: AcmeUsdThreshold300);

        using var response = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover);

        var root = await ReadJsonAsync(response);
        Assert.Equal(("Approved", 1), (root.GetProperty("status").GetString(), root.GetProperty("requiredApprovals").GetInt32()));
    }

    [Fact]
    public async Task Threshold_RemainderWhoseOrderTotalStaysBelow_NeedsOneApprover()
    {
        // Executed 100.00 + this 150.00 = 250.00, at most the threshold. The freed requests (Failed, Rejected), another
        // order, another currency and another tenant's requests never count.
        var store = new FakeRefundRequestStore()
            .Add(Acme, Request(status: RefundRequestStatus.Executed, amount: 100.00m, approvedAmount: 100.00m))
            .Add(Acme, Request(status: RefundRequestStatus.Failed, approvedAmount: 300.00m))
            .Add(Acme, Request(status: RefundRequestStatus.Rejected))
            .Add(Acme, Request(status: RefundRequestStatus.Executed, orderId: "ord-1002", approvedAmount: 450.00m))
            .Add(Acme, Request(status: RefundRequestStatus.Executed, currency: "EUR", approvedAmount: 450.00m))
            .Add(Other, Request(status: RefundRequestStatus.Executed, approvedAmount: 450.00m));
        var remainder = Request(amount: 150.00m);
        store.Add(Acme, remainder);
        var balances = new FakeRefundBalanceReader().Set("ord-1001", new RefundBalance(100.00m, 350.00m));
        using var client = CreateClient(store, settings: AcmeUsdThreshold300, balances: balances);

        using var response = await ApproveAsync(client, remainder.Id, TestApiKeys.AcmeApprover);

        var root = await ReadJsonAsync(response);
        Assert.Equal(("Approved", 1), (root.GetProperty("status").GetString(), root.GetProperty("requiredApprovals").GetInt32()));
    }

    [Fact]
    public async Task Threshold_DeadLetteredRequest_CountsTowardTheOrderTotalButNotTheCap()
    {
        // 200.00 got one approver, the backend refunded it, then the request dead-lettered: its outcome is unknown, so it
        // counts toward the order total (200.00 + 250.00 is above the threshold). The cap comes from the live balance and
        // no reservation, so the whole 250.00 can still be approved.
        var deadLettered = Request(
            status: RefundRequestStatus.DeadLettered, created: Created, decidedAt: Now, decidedBy: "jane", approvedBy: ["jane"],
            amount: 200.00m, approvedAmount: 200.00m);
        var remainder = Request(created: Created.AddHours(1), amount: 250.00m);
        var store = new FakeRefundRequestStore().Add(Acme, deadLettered).Add(Acme, remainder);
        var balances = new FakeRefundBalanceReader().Set("ord-1001", new RefundBalance(200.00m, 250.00m));
        using var client = CreateClient(store, settings: AcmeUsdThreshold300, balances: balances);

        var listed = await ListSingleAsync(client);
        Assert.Equal(
            (2, 0m, 250.00m),
            (listed.GetProperty("requiredApprovals").GetInt32(), listed.GetProperty("reservedAmount").GetDecimal(),
                listed.GetProperty("remainingAmount").GetDecimal()));

        using var first = await ApproveAsync(client, remainder.Id, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var pending = await ReadJsonAsync(first);
        Assert.Equal(
            ("Pending", 2, 250.00m),
            (pending.GetProperty("status").GetString(), pending.GetProperty("requiredApprovals").GetInt32(),
                pending.GetProperty("approvedAmount").GetDecimal()));

        using var second = await ApproveAsync(client, remainder.Id, TestApiKeys.AcmeSecondApprover);
        Assert.Equal("Approved", (await ReadJsonAsync(second)).GetProperty("status").GetString());
        Assert.Equal(2, store.Decisions.Count);
    }

    [Fact]
    public async Task Threshold_ApprovedSiblingFailsBetweenTwoApprovals_CountDropsAndTheNextApprovalCompletes()
    {
        // 200.00 approved and reserved + this 250.00 is above the threshold; once the sibling fails, 250.00 alone is not.
        var sibling = Request(
            status: RefundRequestStatus.Approved, created: Created, decidedAt: Now, decidedBy: "jane", amount: 200.00m,
            approvedAmount: 200.00m);
        var request = Request(created: Created.AddHours(1), amount: 250.00m);
        var store = new FakeRefundRequestStore().Add(Acme, sibling).Add(Acme, request);
        var balances = new FakeRefundBalanceReader().Set("ord-1001", new RefundBalance(0m, 450.00m));
        using var client = CreateClient(store, settings: AcmeUsdThreshold300, balances: balances);

        using var first = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover);
        var pending = await ReadJsonAsync(first);
        Assert.Equal(("Pending", 2), (pending.GetProperty("status").GetString(), pending.GetProperty("requiredApprovals").GetInt32()));

        store.Add(Acme, sibling with { Status = RefundRequestStatus.Failed });

        var listed = await ListSingleAsync(client);
        Assert.Equal(
            ("Pending", 1, 1),
            (listed.GetProperty("status").GetString(), listed.GetProperty("requiredApprovals").GetInt32(),
                listed.GetProperty("approvedBy").GetArrayLength()));

        using var second = await ApproveAsync(client, request.Id, TestApiKeys.AcmeSecondApprover);
        var approved = await ReadJsonAsync(second);
        Assert.Equal(
            ("Approved", 1, 2),
            (approved.GetProperty("status").GetString(), approved.GetProperty("requiredApprovals").GetInt32(),
                approved.GetProperty("approvedBy").GetArrayLength()));
        Assert.Equal(2, store.Decisions.Count);
    }

    [Fact]
    public async Task Threshold_DeadLetteredOfAnotherTenantOrderOrCurrency_NeverCounts()
    {
        var store = new FakeRefundRequestStore()
            .Add(Other, Request(status: RefundRequestStatus.DeadLettered, approvedAmount: 450.00m))
            .Add(Acme, Request(status: RefundRequestStatus.DeadLettered, orderId: "ord-1002", approvedAmount: 450.00m))
            .Add(Acme, Request(status: RefundRequestStatus.DeadLettered, currency: "EUR", approvedAmount: 450.00m));
        var request = Request(amount: 250.00m);
        store.Add(Acme, request);
        using var client = CreateClient(store, settings: AcmeUsdThreshold300);

        Assert.Equal(1, (await ListSingleAsync(client)).GetProperty("requiredApprovals").GetInt32());

        using var response = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover);

        var root = await ReadJsonAsync(response);
        Assert.Equal(("Approved", 1), (root.GetProperty("status").GetString(), root.GetProperty("requiredApprovals").GetInt32()));
    }

    [Fact]
    public async Task Threshold_ComesFromStoredRows_NeverFromTheBody()
    {
        // A small partial amount in the body does not lower the order total: 200.00 executed + 250.00 proposed.
        var store = new FakeRefundRequestStore()
            .Add(Acme, Request(status: RefundRequestStatus.Executed, approvedAmount: 200.00m));
        var remainder = Request(amount: 250.00m);
        store.Add(Acme, remainder);
        var balances = new FakeRefundBalanceReader().Set("ord-1001", new RefundBalance(200.00m, 250.00m));
        using var client = CreateClient(store, settings: AcmeUsdThreshold300, balances: balances);

        using var response = await ApproveAsync(client, remainder.Id, TestApiKeys.AcmeApprover, """{"amount": 10.00}""");

        var root = await ReadJsonAsync(response);
        Assert.Equal(("Pending", 2), (root.GetProperty("status").GetString(), root.GetProperty("requiredApprovals").GetInt32()));
    }

    [Fact]
    public async Task Approve_AmountReservedByAnApprovedRequest_409AndTheRestApproves()
    {
        // 300.00 of the order is approved and not executed yet, so the marketplace still shows 450.00 refundable.
        var approved = Request(
            status: RefundRequestStatus.Approved, created: Created, decidedAt: Now, decidedBy: "jane", approvedAmount: 300.00m);
        var second = Request(created: Created.AddHours(1));
        var store = new FakeRefundRequestStore().Add(Acme, approved).Add(Acme, second);
        using var client = CreateClient(store);

        var listed = await ListSingleAsync(client);
        Assert.Equal(
            (0m, 300.00m, 150.00m),
            (listed.GetProperty("refundedAmount").GetDecimal(), listed.GetProperty("reservedAmount").GetDecimal(),
                listed.GetProperty("remainingAmount").GetDecimal()));

        foreach (var json in new string?[] { null, """{"amount": 150.01}""" })
        {
            using var refused = await ApproveAsync(client, second.Id, TestApiKeys.AcmeApprover, json);
            await AssertExceedsRemainingAsync(refused, 150.00m);
        }

        Assert.Empty(store.Decisions);

        using var rest = await ApproveAsync(client, second.Id, TestApiKeys.AcmeApprover, """{"amount": 150.00}""");

        Assert.Equal(HttpStatusCode.OK, rest.StatusCode);
        var root = await ReadJsonAsync(rest);
        Assert.Equal(("Approved", 150.00m, 300.00m), (
            root.GetProperty("status").GetString(), root.GetProperty("approvedAmount").GetDecimal(),
            root.GetProperty("reservedAmount").GetDecimal()));
    }

    [Fact]
    public async Task Approve_EverythingReserved_CanOnlyBeRejected()
    {
        var store = new FakeRefundRequestStore()
            .Add(Acme, Request(status: RefundRequestStatus.Approved, approvedAmount: 200.00m))
            .Add(Acme, Request(status: RefundRequestStatus.Approved, approvedAmount: 250.00m));
        var request = Request();
        store.Add(Acme, request);
        using var client = CreateClient(store);

        using var refused = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover, """{"amount": 0.01}""");

        await AssertExceedsRemainingAsync(refused, 0.00m);
        Assert.Empty(store.Decisions);
    }

    [Theory]
    [InlineData(RefundRequestStatus.Failed)]
    [InlineData(RefundRequestStatus.DeadLettered)]
    [InlineData(RefundRequestStatus.Rejected)]
    public async Task Approve_FailedDeadLetteredOrRejectedRequest_FreesItsReservation(RefundRequestStatus status)
    {
        var freed = Request(status: status, approvedAmount: status == RefundRequestStatus.Rejected ? null : 300.00m);
        var request = Request();
        var store = new FakeRefundRequestStore().Add(Acme, freed).Add(Acme, request);
        using var client = CreateClient(store);

        using var response = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = await ReadJsonAsync(response);
        Assert.Equal(("Approved", 450.00m, 0m), (
            root.GetProperty("status").GetString(), root.GetProperty("approvedAmount").GetDecimal(),
            root.GetProperty("reservedAmount").GetDecimal()));
    }

    [Fact]
    public async Task Approve_AnotherTenantsOrOrdersReservation_NeverCounts()
    {
        var request = Request();
        var store = new FakeRefundRequestStore()
            .Add(Other, Request(status: RefundRequestStatus.Approved, approvedAmount: 450.00m))
            .Add(Acme, Request(status: RefundRequestStatus.Approved, orderId: "ord-1002", approvedAmount: 450.00m))
            .Add(Acme, request);
        using var client = CreateClient(store);

        Assert.Equal(0m, (await ListSingleAsync(client)).GetProperty("reservedAmount").GetDecimal());

        using var response = await ApproveAsync(client, request.Id, TestApiKeys.AcmeApprover);

        Assert.Equal("Approved", (await ReadJsonAsync(response)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task List_ReservedAmountShownWhenTheBalanceIsUnknown()
    {
        var store = new FakeRefundRequestStore().Add(Acme, Request(status: RefundRequestStatus.Approved, approvedAmount: 100.00m));
        var request = Request();
        store.Add(Acme, request);
        var balances = new FakeRefundBalanceReader().Set("ord-1001", null);
        using var client = CreateClient(store, balances: balances);

        var listed = await ListSingleAsync(client);

        Assert.Equal(100.00m, listed.GetProperty("reservedAmount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("remainingAmount").ValueKind);
    }

    private async Task<JsonElement> ListSingleAsync(HttpClient client)
    {
        using var response = await SendAsync(client, "GET", RefundRequestEndpoints.Path, TestApiKeys.AcmeApprover);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.Single((await ReadJsonAsync(response)).GetProperty("items").EnumerateArray());
    }

    private static (decimal Refunded, decimal Remaining) Balance(JsonElement item) =>
        (item.GetProperty("refundedAmount").GetDecimal(), item.GetProperty("remainingAmount").GetDecimal());

    private static SupportPilot.Marketplace.PaymentRefund Refund(string key, decimal amount) =>
        new("acme", key, "ord-1001", "usr-1001", ["pay-1001"], amount, "USD");

    private async Task AssertExceedsRemainingAsync(HttpResponseMessage response, decimal remaining)
    {
        await AssertProblemAsync(response, HttpStatusCode.Conflict, RefundRequestEndpoints.AmountExceedsRemainingTitle);
        var root = await ReadJsonAsync(response);
        Assert.Equal("amount_exceeds_remaining", root.GetProperty("code").GetString());
        Assert.Equal(remaining, root.GetProperty("remainingAmount").GetDecimal());
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, Guid id, string apiKey, string? json = null) =>
        SendAsync(client, "POST", $"{RefundRequestEndpoints.Path}/{id}/approve", apiKey, json is null ? null : Json(json));

    private async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.Clone();
    }

    private async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string title)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(title, (await ReadJsonAsync(response)).GetProperty("title").GetString());
    }

    private static KeyValuePair<string, string?>[] AcmeUsdThreshold => [new("Refunds:SecondApprovalThresholds:acme:USD", "400")];

    private static KeyValuePair<string, string?>[] RateLimitOfTwo => [new("Refunds:RateLimit:PermitLimit", "2")];

    private HttpClient CreateClient(
        FakeRefundRequestStore store,
        TimeSpan? dependencyTimeout = null,
        ILoggerProvider? loggerProvider = null,
        IEnumerable<KeyValuePair<string, string?>>? settings = null,
        FakeRefundBalanceReader? balances = null,
        bool realMarketplace = false,
        Action<IServiceProvider>? onCreated = null)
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
                // By default nothing of an order has been refunded; realMarketplace keeps the app's live marketplace.
                if (!realMarketplace)
                {
                    services.AddSingleton<IRefundBalanceReader>(balances ?? new FakeRefundBalanceReader());
                }

                services.AddSingleton<TimeProvider>(new FixedTimeProvider(Now));
                if (dependencyTimeout is { } timeout)
                {
                    services.Configure<TicketOptions>(options => options.DependencyTimeout = timeout);
                }
            });
        });
        var client = factory.CreateClient();
        // The fake applies the same thresholds and reads the same balances as the app.
        store.Policy = factory.Services.GetRequiredService<RefundApprovalPolicy>();
        store.Balances = factory.Services.GetRequiredService<IRefundBalanceReader>();
        onCreated?.Invoke(factory.Services);
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string method, string path, string? apiKey, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = content };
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
        RefundRequestKind kind = RefundRequestKind.Refund,
        decimal? approvedAmount = null) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), "usr-1001", orderId, ["pay-1001"], amount, currency, Reason, status,
            kind, created ?? Created, decidedAt, decidedBy, approvedBy ?? [], approvedAmount, 0m, 0m);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Content without a Content-Length, so the body is streamed (chunked).</summary>
    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
