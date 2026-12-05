using System.Text.Json;
using System.Text.RegularExpressions;

namespace SupportPilot.Marketplace.Tests;

public partial class MarketplaceSeedTests
{
    [Fact]
    public void LoadEmbedded_LoadsBothTenantsWithRequiredCoverage()
    {
        var data = MarketplaceSeed.LoadEmbedded();

        Assert.Equal(["acme", "globex"], data.Tenants.Keys.Order(StringComparer.Ordinal));
        // acme has a second open dispute: dsp-1003 on ord-1008, whose payment was already released (a clawback).
        var openDisputes = new Dictionary<string, int> { ["acme"] = 2, ["globex"] = 1 };
        foreach (var tenant in data.Tenants.Values)
        {
            var users = tenant.Users.Values;
            Assert.True(users.Count(user => user.Role == UserRole.Client) >= 2, $"{tenant.TenantId}: at least 2 clients");
            Assert.True(users.Count(user => user.Role == UserRole.Freelancer) >= 2, $"{tenant.TenantId}: at least 2 freelancers");
            Assert.All(users, user => Assert.Equal(tenant.TenantId, user.TenantId));

            var orders = tenant.Orders.Values;
            Assert.True(orders.Length >= 5, $"{tenant.TenantId}: at least 5 orders");
            foreach (var status in new[] { OrderStatus.InProgress, OrderStatus.Delivered, OrderStatus.Completed, OrderStatus.Disputed })
            {
                Assert.Contains(orders, order => order.Status == status);
            }

            var payments = tenant.Payments.Values;
            Assert.Contains(payments, payment => payment.Status == PaymentStatus.OnHold
                && !string.IsNullOrWhiteSpace(payment.HoldReason)
                && payment.ExpectedReleaseAt is not null);
            Assert.Contains(payments, payment => payment.Status == PaymentStatus.Released);
            Assert.Contains(payments, payment => payment.Status == PaymentStatus.Refunded);

            var disputes = tenant.Disputes.Values;
            Assert.Equal(openDisputes[tenant.TenantId], disputes.Count(dispute => dispute.Status == DisputeStatus.Open));
            var resolved = Assert.Single(disputes, dispute => dispute.Status == DisputeStatus.Resolved);
            Assert.False(string.IsNullOrWhiteSpace(resolved.Resolution));
            Assert.NotNull(resolved.ResolvedAt);
        }

        // Ids shared by both tenants (with different data) prove lookups are scoped by tenant, not by id alone.
        var acme = data.Tenants["acme"];
        var globex = data.Tenants["globex"];
        Assert.NotEqual(acme.Users["usr-1001"].DisplayName, globex.Users["usr-1001"].DisplayName);
        Assert.NotEqual(acme.Orders["ord-1001"].Title, globex.Orders["ord-1001"].Title);
        Assert.NotEqual(acme.Payments["pay-1001"].Status, globex.Payments["pay-1001"].Status);
        Assert.NotEqual(acme.Disputes["dsp-1001"].Reason, globex.Disputes["dsp-1001"].Reason);
    }

    [Fact]
    public void Seed_RefundedAmount_DerivedFromStatus()
    {
        var data = MarketplaceSeed.LoadEmbedded();

        foreach (var tenant in data.Tenants.Values)
        {
            // pay-1005 is the only Refunded payment of each tenant: refunded in full, nothing left.
            var refunded = Assert.Single(tenant.Payments.Values, payment => payment.Status == PaymentStatus.Refunded);
            Assert.Equal("pay-1005", refunded.Id);
            Assert.Equal(refunded.Amount, refunded.RefundedAmount);
            Assert.Equal(0m, refunded.RemainingAmount);

            Assert.All(tenant.Payments.Values.Where(payment => payment.Status != PaymentStatus.Refunded), payment =>
            {
                Assert.Equal(0m, payment.RefundedAmount);
                Assert.Equal(payment.Amount, payment.RemainingAmount);
            });
        }

        // An inline seed derives it the same way.
        Assert.Equal(0m, MarketplaceSeed.Parse(SeedJson.MinimalValid).Tenants["t1"].Payments["p-1"].RefundedAmount);
    }

    [Fact]
    public void EmbeddedSeed_HasNoEmailOrPhoneFields()
    {
        using var document = JsonDocument.Parse(MarketplaceSeed.ReadEmbeddedJson());

        var names = new List<string>();
        var values = new List<string>();
        Collect(document.RootElement, names, values);

        Assert.NotEmpty(values);
        Assert.DoesNotContain(names, name => name.Contains("email", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, name => name.Contains("phone", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(values, value => EmailPattern().IsMatch(value));
    }

    [Fact]
    public void EmbeddedSeed_DatesAreFixedUtcLiterals()
    {
        var data = MarketplaceSeed.LoadEmbedded();

        var dates = data.Tenants.Values.SelectMany(tenant =>
            tenant.Users.Values.Select(user => (DateTimeOffset?)user.JoinedAt)
                .Concat(tenant.Orders.Values.SelectMany(order => new[] { order.CreatedAt, order.DueAt, order.DeliveredAt }))
                .Concat(tenant.Payments.Values.SelectMany(payment => new[] { payment.CreatedAt, payment.ExpectedReleaseAt, payment.ReleasedAt }))
                .Concat(tenant.Disputes.Values.SelectMany(dispute => new[] { dispute.OpenedAt, dispute.ResolvedAt })))
            .OfType<DateTimeOffset>()
            .ToList();

        Assert.NotEmpty(dates);
        Assert.All(dates, date => Assert.Equal(TimeSpan.Zero, date.Offset));
    }

    [Fact]
    public void Parse_MinimalValidSeed_Succeeds()
    {
        var data = MarketplaceSeed.Parse(SeedJson.MinimalValid);

        Assert.Equal(["t1", "t2"], data.Tenants.Keys.Order(StringComparer.Ordinal));
        var t1 = data.Tenants["t1"];
        Assert.Equal(
            new MarketplaceUser("u-c", "t1", "Client One", UserRole.Client, "IE", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            t1.Users["u-c"]);
        Assert.Equal(
            new Order("o-1", "t1", "u-c", "u-f", "Work", 10.50m, "USD", OrderStatus.Delivered,
                Utc(2026, 2, 1), Utc(2026, 2, 10), Utc(2026, 2, 9)),
            t1.Orders["o-1"]);
        Assert.Equal(
            new Payment("p-1", "t1", "o-1", 10.50m, "USD", PaymentStatus.OnHold, Utc(2026, 2, 1), "Review window", Utc(2026, 2, 16), null, 0m),
            t1.Payments["p-1"]);
        Assert.Equal(
            new Dispute("d-1", "t1", "o-1", "u-c", "Late", DisputeStatus.Resolved, Utc(2026, 2, 11), Utc(2026, 2, 12), "Partial refund"),
            t1.Disputes["d-1"]);
        Assert.Equal("t2", Assert.Single(data.Tenants["t2"].Users.Values).TenantId);
        Assert.Empty(data.Tenants["t2"].Orders);
    }

    public static TheoryData<string, string, string, string[]> InvalidSeeds => new()
    {
        { "malformed JSON", "\"tenantId\": \"t2\",", "\"tenantId\": \"t2\"", ["not valid JSON", "LineNumber"] },
        { "unknown tenant member", "\"tenantId\": \"t2\",", "\"tenantId\": \"t2\", \"extra\": 1,", ["not valid JSON", "extra"] },
        { "unknown record member", "\"title\": \"Work\",", "\"title\": \"Work\", \"notes\": \"x\",", ["'t1'", "order 'o-1'", "notes"] },
        { "unknown enum value", "\"role\": \"Freelancer\"", "\"role\": \"Admin\"", ["'t1'", "user 'u-f'"] },
        { "integer enum value", "\"status\": \"Delivered\"", "\"status\": 1", ["'t1'", "order 'o-1'"] },
        { "differently cased enum value", "\"role\": \"Freelancer\"", "\"role\": \"freelancer\"", ["'t1'", "user 'u-f'"] },
        { "combined enum value", "\"role\": \"Freelancer\"", "\"role\": \"Client, Freelancer\"", ["'t1'", "user 'u-f'"] },
        { "missing required field", "\"orderId\": \"o-1\", \"amount\"", "\"amount\"", ["'t1'", "payment 'p-1'", "orderId"] },
        { "null required field", "\"title\": \"Work\"", "\"title\": null", ["'t1'", "order 'o-1'", "title"] },
        { "empty tenant id", "\"tenantId\": \"t2\"", "\"tenantId\": \"  \"", ["tenant at index 1", "empty tenantId"] },
        { "duplicate tenant", "\"tenantId\": \"t2\"", "\"tenantId\": \"t1\"", ["'t1'", "more than once"] },
        { "empty record id", "\"id\": \"u-x\"", "\"id\": \"\"", ["'t2'", "user at index 0", "empty id"] },
        { "duplicate record id", "\"id\": \"u-f\"", "\"id\": \"u-c\"", ["'t1'", "user id 'u-c'", "more than once"] },
        { "client is a freelancer", "\"clientId\": \"u-c\"", "\"clientId\": \"u-f\"", ["'t1'", "order 'o-1'", "clientId 'u-f'"] },
        { "freelancer is a client", "\"freelancerId\": \"u-f\"", "\"freelancerId\": \"u-c\"", ["'t1'", "order 'o-1'", "freelancerId 'u-c'"] },
        { "dangling client", "\"clientId\": \"u-c\"", "\"clientId\": \"u-nobody\"", ["'t1'", "order 'o-1'", "u-nobody"] },
        { "cross-tenant client", "\"clientId\": \"u-c\"", "\"clientId\": \"u-x\"", ["'t1'", "order 'o-1'", "u-x"] },
        { "dangling payment order", "\"orderId\": \"o-1\", \"amount\"", "\"orderId\": \"o-9\", \"amount\"", ["'t1'", "payment 'p-1'", "o-9"] },
        { "dangling dispute order", "\"orderId\": \"o-1\", \"openedById\"", "\"orderId\": \"o-9\", \"openedById\"", ["'t1'", "dispute 'd-1'", "o-9"] },
        { "dangling dispute opener", "\"openedById\": \"u-c\"", "\"openedById\": \"u-nobody\"", ["'t1'", "dispute 'd-1'", "u-nobody"] },
        { "cross-tenant dispute opener", "\"openedById\": \"u-c\"", "\"openedById\": \"u-x\"", ["'t1'", "dispute 'd-1'", "u-x"] },
        { "negative order amount", "\"title\": \"Work\", \"amount\": 10.50", "\"title\": \"Work\", \"amount\": -1", ["'t1'", "order 'o-1'", "negative"] },
        { "negative payment amount", "\"orderId\": \"o-1\", \"amount\": 10.50", "\"orderId\": \"o-1\", \"amount\": -0.01", ["'t1'", "payment 'p-1'", "negative"] },
        { "lowercase order currency", "\"currency\": \"USD\", \"status\": \"Delivered\"", "\"currency\": \"usd\", \"status\": \"Delivered\"", ["'t1'", "order 'o-1'", "usd"] },
        { "short payment currency", "\"currency\": \"USD\", \"status\": \"OnHold\"", "\"currency\": \"US\", \"status\": \"OnHold\"", ["'t1'", "payment 'p-1'", "'US'"] },
        { "non-ASCII currency", "\"currency\": \"USD\", \"status\": \"OnHold\"", "\"currency\": \"ÜSD\", \"status\": \"OnHold\"", ["'t1'", "payment 'p-1'", "ÜSD"] },
        { "OnHold without reason", "\"holdReason\": \"Review window\", ", "", ["'t1'", "payment 'p-1'", "OnHold"] },
        { "OnHold with blank reason", "\"holdReason\": \"Review window\"", "\"holdReason\": \"  \"", ["'t1'", "payment 'p-1'", "OnHold"] },
        { "OnHold without release date", ", \"expectedReleaseAt\": \"2026-02-16T00:00:00Z\"", "", ["'t1'", "payment 'p-1'", "OnHold"] },
        { "Resolved without resolution", ", \"resolution\": \"Partial refund\"", "", ["'t1'", "dispute 'd-1'", "Resolved"] },
        { "Resolved without date", "\"resolvedAt\": \"2026-02-12T00:00:00Z\", ", "", ["'t1'", "dispute 'd-1'", "Resolved"] },
    };

    [Theory]
    [MemberData(nameof(InvalidSeeds))]
    public void Parse_InvalidSeed_Throws(string rule, string original, string replacement, string[] expectedInMessage)
    {
        Assert.Contains(original, SeedJson.MinimalValid);
        var json = SeedJson.MinimalValid.Replace(original, replacement, StringComparison.Ordinal);

        var exception = Assert.Throws<InvalidOperationException>(() => MarketplaceSeed.Parse(json));

        Assert.All(expectedInMessage, expected => Assert.True(
            exception.Message.Contains(expected, StringComparison.Ordinal),
            $"{rule}: expected '{expected}' in the message: {exception.Message}"));
    }

    [Fact]
    public void Parse_MalformedJson_HasJsonExceptionAsInner()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => MarketplaceSeed.Parse("{ \"tenants\": [ "));

        Assert.IsType<JsonException>(exception.InnerException, exactMatch: false);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{ \"tenants\": null }")]
    [InlineData("{ \"tenants\": [ null ] }")]
    [InlineData("{ \"tenants\": [ { \"tenantId\": \"t\", \"users\": [ null ], \"orders\": [], \"payments\": [], \"disputes\": [] } ] }")]
    public void Parse_EmptyOrNullParts_Throw(string json)
    {
        Assert.Throws<InvalidOperationException>(() => MarketplaceSeed.Parse(json));
    }

    private static DateTimeOffset Utc(int year, int month, int day) => new(year, month, day, 0, 0, 0, TimeSpan.Zero);

    private static void Collect(JsonElement element, List<string> names, List<string> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    names.Add(property.Name);
                    Collect(property.Value, names, values);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Collect(item, names, values);
                }

                break;
            case JsonValueKind.String:
                values.Add(element.GetString()!);
                break;
        }
    }

    [GeneratedRegex(@"[^\s@]+@[^\s@]+\.[^\s@]+")]
    private static partial Regex EmailPattern();
}
