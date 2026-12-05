using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SupportPilot.Marketplace;

/// <summary>
/// Parses and validates the sample marketplace seed: the embedded <c>SeedData/marketplace.json</c>, or
/// any JSON of the same shape.
/// </summary>
public static class MarketplaceSeed
{
    internal const string ResourceName = "marketplace.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        Converters =
        {
            new StrictEnumConverter<UserRole>(),
            new StrictEnumConverter<OrderStatus>(),
            new StrictEnumConverter<PaymentStatus>(),
            new StrictEnumConverter<DisputeStatus>(),
        },
    };

    /// <summary>Reads the embedded seed and parses it with <see cref="Parse"/>.</summary>
    /// <exception cref="InvalidOperationException">The embedded seed is missing or invalid.</exception>
    public static MarketplaceData LoadEmbedded() => Parse(ReadEmbeddedJson());

    /// <summary>
    /// Parses and validates a seed. Parsing is strict: unknown members, unknown enum values and missing
    /// required fields are rejected. Ids are unique per entity type and tenant, every reference
    /// resolves within the same tenant, amounts are not negative, currencies are three letters A–Z, an
    /// <c>OnHold</c> payment has a hold reason and an expected release date, and a <c>Resolved</c>
    /// dispute has a resolution and a resolution date.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The seed breaks a rule; the message names the tenant and the record. Malformed JSON has the
    /// <see cref="JsonException"/> as its inner exception.
    /// </exception>
    public static MarketplaceData Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        SeedFile? file;
        try
        {
            file = JsonSerializer.Deserialize<SeedFile>(json, SerializerOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"Marketplace seed is not valid JSON: {exception.Message}", exception);
        }

        if (file is null)
        {
            throw new InvalidOperationException("Marketplace seed is empty.");
        }

        var tenantIds = new HashSet<string>(StringComparer.Ordinal);
        var tenants = new List<MarketplaceTenant>();
        for (var index = 0; index < file.Tenants.Count; index++)
        {
            var tenant = file.Tenants[index];
            if (tenant is null || string.IsNullOrWhiteSpace(tenant.TenantId))
            {
                throw new InvalidOperationException($"Marketplace seed: the tenant at index {index} has an empty tenantId.");
            }

            if (!tenantIds.Add(tenant.TenantId))
            {
                throw new InvalidOperationException($"Marketplace seed: tenant '{tenant.TenantId}' appears more than once.");
            }

            tenants.Add(ParseTenant(tenant));
        }

        return new MarketplaceData(tenants);
    }

    internal static string ReadEmbeddedJson()
    {
        using var stream = typeof(MarketplaceSeed).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded marketplace seed '{ResourceName}' could not be read.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static MarketplaceTenant ParseTenant(SeedTenant tenant)
    {
        var tenantId = tenant.TenantId;

        var users = ParseRecords<SeedUser>(tenantId, "user", tenant.Users, user => user.Id)
            .Select(user => new MarketplaceUser(user.Id, tenantId, user.DisplayName, user.Role, user.Country, user.JoinedAt))
            .ToDictionary(user => user.Id, StringComparer.Ordinal);

        var orders = ParseRecords<SeedOrder>(tenantId, "order", tenant.Orders, order => order.Id)
            .Select(order =>
            {
                RequireParty(tenantId, order.Id, "clientId", order.ClientId, UserRole.Client, users);
                RequireParty(tenantId, order.Id, "freelancerId", order.FreelancerId, UserRole.Freelancer, users);
                RequireMoney(tenantId, "order", order.Id, order.Amount, order.Currency);
                return new Order(
                    order.Id, tenantId, order.ClientId, order.FreelancerId, order.Title, order.Amount, order.Currency,
                    order.Status, order.CreatedAt, order.DueAt, order.DeliveredAt);
            })
            .ToDictionary(order => order.Id, StringComparer.Ordinal);

        var payments = ParseRecords<SeedPayment>(tenantId, "payment", tenant.Payments, payment => payment.Id)
            .Select(payment =>
            {
                RequireOrder(tenantId, "payment", payment.Id, payment.OrderId, orders);
                RequireMoney(tenantId, "payment", payment.Id, payment.Amount, payment.Currency);
                if (payment.Status == PaymentStatus.OnHold
                    && (string.IsNullOrWhiteSpace(payment.HoldReason) || payment.ExpectedReleaseAt is null))
                {
                    throw Invalid(tenantId, $"payment '{payment.Id}' is OnHold but has no holdReason or expectedReleaseAt.");
                }

                // The seed has no refunded amount: a Refunded payment was refunded in full, any other not at all.
                return new Payment(
                    payment.Id, tenantId, payment.OrderId, payment.Amount, payment.Currency, payment.Status,
                    payment.CreatedAt, payment.HoldReason, payment.ExpectedReleaseAt, payment.ReleasedAt,
                    payment.Status == PaymentStatus.Refunded ? payment.Amount : 0m);
            })
            .ToList();

        var disputes = ParseRecords<SeedDispute>(tenantId, "dispute", tenant.Disputes, dispute => dispute.Id)
            .Select(dispute =>
            {
                RequireOrder(tenantId, "dispute", dispute.Id, dispute.OrderId, orders);
                if (!users.ContainsKey(dispute.OpenedById))
                {
                    throw Invalid(tenantId, $"dispute '{dispute.Id}' has openedById '{dispute.OpenedById}', which is not a user of this tenant.");
                }

                if (dispute.Status == DisputeStatus.Resolved
                    && (string.IsNullOrWhiteSpace(dispute.Resolution) || dispute.ResolvedAt is null))
                {
                    throw Invalid(tenantId, $"dispute '{dispute.Id}' is Resolved but has no resolution or resolvedAt.");
                }

                return new Dispute(
                    dispute.Id, tenantId, dispute.OrderId, dispute.OpenedById, dispute.Reason, dispute.Status,
                    dispute.OpenedAt, dispute.ResolvedAt, dispute.Resolution);
            })
            .ToList();

        return new MarketplaceTenant(tenantId, users.Values, orders.Values, payments, disputes);
    }

    /// <summary>
    /// Deserializes each record of one entity type, rejecting empty and duplicate ids. Each record is
    /// deserialized on its own so that an error names the tenant and the record id.
    /// </summary>
    private static List<T> ParseRecords<T>(string tenantId, string kind, List<JsonElement> elements, Func<T, string> idOf)
        where T : class
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var records = new List<T>(elements.Count);
        for (var index = 0; index < elements.Count; index++)
        {
            var element = elements[index];
            var label = element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("id", out var idElement)
                && idElement.ValueKind == JsonValueKind.String
                    ? $"'{idElement.GetString()}'"
                    : $"at index {index}";

            T? record;
            try
            {
                record = element.Deserialize<T>(SerializerOptions);
            }
            catch (JsonException exception)
            {
                throw new InvalidOperationException(
                    $"Marketplace seed, tenant '{tenantId}': {kind} {label} is invalid: {exception.Message}", exception);
            }

            if (record is null)
            {
                throw Invalid(tenantId, $"{kind} {label} is null.");
            }

            var id = idOf(record);
            if (string.IsNullOrWhiteSpace(id))
            {
                throw Invalid(tenantId, $"{kind} at index {index} has an empty id.");
            }

            if (!ids.Add(id))
            {
                throw Invalid(tenantId, $"{kind} id '{id}' appears more than once.");
            }

            records.Add(record);
        }

        return records;
    }

    private static void RequireParty(
        string tenantId, string orderId, string field, string userId, UserRole role, Dictionary<string, MarketplaceUser> users)
    {
        if (!users.TryGetValue(userId, out var user) || user.Role != role)
        {
            throw Invalid(tenantId, $"order '{orderId}' has {field} '{userId}', which is not a {role} user of this tenant.");
        }
    }

    private static void RequireOrder(string tenantId, string kind, string id, string orderId, Dictionary<string, Order> orders)
    {
        if (!orders.ContainsKey(orderId))
        {
            throw Invalid(tenantId, $"{kind} '{id}' has orderId '{orderId}', which is not an order of this tenant.");
        }
    }

    private static void RequireMoney(string tenantId, string kind, string id, decimal amount, string currency)
    {
        if (amount < 0)
        {
            throw Invalid(tenantId, $"{kind} '{id}' has a negative amount ({amount.ToString(CultureInfo.InvariantCulture)}).");
        }

        if (currency.Length != 3 || !currency.All(character => character is >= 'A' and <= 'Z'))
        {
            throw Invalid(tenantId, $"{kind} '{id}' has currency '{currency}'; expected three uppercase letters A-Z.");
        }
    }

    private static InvalidOperationException Invalid(string tenantId, string problem) =>
        new($"Marketplace seed, tenant '{tenantId}': {problem}");
}
