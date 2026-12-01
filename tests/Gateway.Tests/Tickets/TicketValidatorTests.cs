using SupportPilot.Gateway.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

public class TicketValidatorTests
{
    private const string Tenant = "acme";
    private const string TenantKey = "X-Tenant-Id";

    private static readonly SubmitTicketRequest Valid = new("Order not delivered", "My order #42 never arrived.", "user-42");

    [Fact]
    public void Validate_ValidRequest_ReturnsNoErrors()
    {
        Assert.Empty(TicketValidator.Validate(Tenant, Valid));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("acme")]
    [InlineData("acme-corp")]
    [InlineData("0shop-1")]
    public void Validate_ValidTenant_IsAccepted(string tenantId)
    {
        Assert.Empty(TicketValidator.Validate(tenantId, Valid));
    }

    [Fact]
    public void Validate_TenantOf63Chars_IsAccepted()
    {
        Assert.Empty(TicketValidator.Validate(new string('a', 63), Valid));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ACME")]
    [InlineData("acme corp")]
    [InlineData("../x")]
    [InlineData("-acme")]
    [InlineData("acme,acme")]
    [InlineData("acme\n")]
    [InlineData("acme_corp")]
    public void Validate_InvalidTenant_ReportsHeaderError(string? tenantId)
    {
        var errors = TicketValidator.Validate(tenantId, Valid);

        Assert.Equal([TenantKey], errors.Keys);
    }

    [Fact]
    public void Validate_TenantOf64Chars_ReportsHeaderError()
    {
        var errors = TicketValidator.Validate(new string('a', 64), Valid);

        Assert.Equal([TenantKey], errors.Keys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public void Validate_MissingOrBlankSubject_ReportsSubjectError(string? subject)
    {
        var errors = TicketValidator.Validate(Tenant, Valid with { Subject = subject });

        Assert.Equal(["subject"], errors.Keys);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public void Validate_SubjectLength_RespectsLimit(int length, bool valid)
    {
        var errors = TicketValidator.Validate(Tenant, Valid with { Subject = new string('s', length) });

        AssertValidity(errors, "subject", valid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_MissingOrBlankBody_ReportsBodyError(string? body)
    {
        var errors = TicketValidator.Validate(Tenant, Valid with { Body = body });

        Assert.Equal(["body"], errors.Keys);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(10_000, true)]
    [InlineData(10_001, false)]
    public void Validate_BodyLength_RespectsLimit(int length, bool valid)
    {
        var errors = TicketValidator.Validate(Tenant, Valid with { Body = new string('b', length) });

        AssertValidity(errors, "body", valid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("user 42")]
    [InlineData(" user42")]
    [InlineData("user42\n")]
    [InlineData("user\t42")]
    [InlineData("user/42")]
    public void Validate_InvalidRequesterId_ReportsRequesterIdError(string? requesterId)
    {
        var errors = TicketValidator.Validate(Tenant, Valid with { RequesterId = requesterId });

        Assert.Equal(["requesterId"], errors.Keys);
    }

    [Theory]
    [InlineData("u")]
    [InlineData("user.name_1@example.com")]
    [InlineData("marketplace:user-42")]
    public void Validate_ValidRequesterId_IsAccepted(string requesterId)
    {
        Assert.Empty(TicketValidator.Validate(Tenant, Valid with { RequesterId = requesterId }));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void Validate_RequesterIdLength_RespectsLimit(int length, bool valid)
    {
        var errors = TicketValidator.Validate(Tenant, Valid with { RequesterId = new string('r', length) });

        AssertValidity(errors, "requesterId", valid);
    }

    [Theory]
    [InlineData("\0")]
    [InlineData("before\0after")]
    [InlineData("trailing\0")]
    public void Validate_SubjectWithNul_ReportsSubjectError(string subject)
    {
        var errors = TicketValidator.Validate(Tenant, Valid with { Subject = subject });

        AssertValidity(errors, "subject", valid: false);
    }

    [Theory]
    [InlineData("\0")]
    [InlineData("before\0after")]
    [InlineData("line one\n\0line two")]
    public void Validate_BodyWithNul_ReportsBodyError(string body)
    {
        var errors = TicketValidator.Validate(Tenant, Valid with { Body = body });

        AssertValidity(errors, "body", valid: false);
    }

    [Fact]
    public void Validate_RequesterIdWithNul_ReportsRequesterIdError()
    {
        var errors = TicketValidator.Validate(Tenant, Valid with { RequesterId = "user\0" + "42" });

        AssertValidity(errors, "requesterId", valid: false);
    }

    [Fact]
    public void Validate_TenantWithNul_ReportsHeaderError()
    {
        var errors = TicketValidator.Validate("acme\0", Valid);

        AssertValidity(errors, TenantKey, valid: false);
    }

    [Fact]
    public void Validate_TabsAndNewlines_AreAccepted()
    {
        var request = Valid with { Subject = "tab\there", Body = "line one\r\nline two\tend" };

        Assert.Empty(TicketValidator.Validate(Tenant, request));
    }

    [Fact]
    public void Validate_ValuesAreNotTrimmed()
    {
        var request = Valid with { Subject = "  padded subject  ", Body = "\nbody\n" };

        Assert.Empty(TicketValidator.Validate(Tenant, request));
    }

    [Fact]
    public void Validate_MultipleErrors_ReportsAll()
    {
        var errors = TicketValidator.Validate("ACME", Valid with { Subject = "", Body = "" });

        Assert.Equal(3, errors.Count);
        Assert.Contains(TenantKey, errors.Keys);
        Assert.Contains("subject", errors.Keys);
        Assert.Contains("body", errors.Keys);
        Assert.All(errors.Values, messages => Assert.NotEmpty(messages));
    }

    [Fact]
    public void Validate_NullRequest_ReportsEveryField()
    {
        var errors = TicketValidator.Validate(null, null);

        Assert.Equal(
            new[] { TenantKey, "body", "requesterId", "subject" },
            errors.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("acme-corp")]
    public void ValidateTenantId_Valid_ReturnsNull(string tenantId)
    {
        Assert.Null(TicketValidator.ValidateTenantId(tenantId));
    }

    [Theory]
    [InlineData(null, "The X-Tenant-Id header is required.")]
    [InlineData("", "The X-Tenant-Id header is required.")]
    [InlineData("ACME", "The X-Tenant-Id header must be a lowercase slug of 1-63 characters (a-z, 0-9, '-'), sent once.")]
    [InlineData("acme,acme", "The X-Tenant-Id header must be a lowercase slug of 1-63 characters (a-z, 0-9, '-'), sent once.")]
    public void ValidateTenantId_Invalid_ReturnsSameMessageAsValidate(string? tenantId, string expected)
    {
        Assert.Equal(expected, TicketValidator.ValidateTenantId(tenantId));
        Assert.Equal([expected], TicketValidator.Validate(tenantId, Valid)[TenantKey]);
    }

    private static void AssertValidity(IDictionary<string, string[]> errors, string key, bool valid)
    {
        if (valid)
        {
            Assert.Empty(errors);
        }
        else
        {
            Assert.Equal([key], errors.Keys);
        }
    }
}
