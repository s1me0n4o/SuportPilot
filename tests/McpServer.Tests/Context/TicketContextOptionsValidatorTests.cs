using SupportPilot.McpServer.Context;

namespace SupportPilot.McpServer.Tests.Context;

public class TicketContextOptionsValidatorTests
{
    private static readonly TicketContextOptionsValidator Validator = new();

    [Theory]
    [InlineData("acme", "usr-1001")]
    [InlineData("a", "u")]
    [InlineData("0tenant-9", "user.name_1@example.com:42")]
    public void Validate_ValidValues_Succeeds(string tenantId, string requesterId)
    {
        var result = Validator.Validate(null, new TicketContextOptions { TenantId = tenantId, RequesterId = requesterId });

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Validate_LongestValidValues_Succeeds()
    {
        var options = new TicketContextOptions { TenantId = new string('a', 63), RequesterId = new string('u', 100) };

        Assert.True(Validator.Validate(null, options).Succeeded);
    }

    public static TheoryData<string?> InvalidTenantIds() => new()
    {
        null!,
        "",
        "Acme",
        "-acme",
        new string('a', 64),
        "acme\n",
        "ac me",
    };

    [Theory]
    [MemberData(nameof(InvalidTenantIds))]
    public void Validate_InvalidTenantId_FailsNamingTheKeyWithoutTheValue(string? tenantId)
    {
        var result = Validator.Validate(null, new TicketContextOptions { TenantId = tenantId, RequesterId = "usr-1001" });

        Assert.True(result.Failed);
        Assert.Contains("Ticket:TenantId", result.FailureMessage);
        Assert.DoesNotContain("Ticket:RequesterId", result.FailureMessage);
        if (!string.IsNullOrEmpty(tenantId))
        {
            Assert.DoesNotContain(tenantId.Trim(), result.FailureMessage);
        }
    }

    public static TheoryData<string?> InvalidRequesterIds() => new()
    {
        null!,
        "",
        new string('u', 101),
        "usr 1001",
        "usr-1001\n",
        "usr/1001",
    };

    [Theory]
    [MemberData(nameof(InvalidRequesterIds))]
    public void Validate_InvalidRequesterId_FailsNamingTheKeyWithoutTheValue(string? requesterId)
    {
        var result = Validator.Validate(null, new TicketContextOptions { TenantId = "acme", RequesterId = requesterId });

        Assert.True(result.Failed);
        Assert.Contains("Ticket:RequesterId", result.FailureMessage);
        Assert.DoesNotContain("Ticket:TenantId", result.FailureMessage);
        if (!string.IsNullOrEmpty(requesterId))
        {
            Assert.DoesNotContain(requesterId.Trim(), result.FailureMessage);
        }
    }

    [Fact]
    public void Validate_BothMissing_ReportsBothKeys()
    {
        var result = Validator.Validate(null, new TicketContextOptions());

        Assert.True(result.Failed);
        Assert.Contains("Ticket:TenantId", result.FailureMessage);
        Assert.Contains("Ticket:RequesterId", result.FailureMessage);
    }
}
