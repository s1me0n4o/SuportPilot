using System.Text.Json;

namespace SupportPilot.Marketplace.Tests;

public class DomainSerializationTests
{
    [Fact]
    public void Enums_SerializeAsStrings()
    {
        var data = MarketplaceSeed.LoadEmbedded().Tenants["acme"];

        Assert.Contains("\"Role\":\"Freelancer\"", JsonSerializer.Serialize(data.Users["usr-2001"]), StringComparison.Ordinal);
        Assert.Contains("\"Status\":\"Delivered\"", JsonSerializer.Serialize(data.Orders["ord-1001"]), StringComparison.Ordinal);
        Assert.Contains("\"Status\":\"OnHold\"", JsonSerializer.Serialize(data.Payments["pay-1001"]), StringComparison.Ordinal);
        Assert.Contains("\"Status\":\"Open\"", JsonSerializer.Serialize(data.Disputes["dsp-1001"]), StringComparison.Ordinal);
    }
}
