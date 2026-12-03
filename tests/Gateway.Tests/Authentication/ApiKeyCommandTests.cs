using System.Text.Json;
using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Tests.Authentication;

public class ApiKeyCommandTests
{
    [Fact]
    public void IsRequested_NewApiKeyWithTenant_ReturnsTrue()
    {
        Assert.True(ApiKeyCommand.IsRequested(["new-api-key", "acme"]));
    }

    [Theory]
    [InlineData("RefundApprover")]
    [InlineData("Tickets")]
    [InlineData("Bogus")]
    public void IsRequested_NewApiKeyWithRoleOption_ReturnsTrue(string role)
    {
        // An unknown role is still the command, so Run prints the usage instead of the host starting.
        Assert.True(ApiKeyCommand.IsRequested(["new-api-key", "acme", "--role", role]));
    }

    public static TheoryData<string[]> NotRequestedArgs => new(
        [],
        ["new-api-key"],
        ["new-api-key", "acme", "extra"],
        ["migrate"],
        ["acme", "new-api-key"],
        ["NEW-API-KEY", "acme"],
        ["new-api-key", "acme", "--role"],
        ["new-api-key", "acme", "--other", "RefundApprover"]);

    [Theory]
    [MemberData(nameof(NotRequestedArgs))]
    public void IsRequested_OtherArgs_ReturnsFalse(string[] args)
    {
        Assert.False(ApiKeyCommand.IsRequested(args));
    }

    [Fact]
    public void Run_ValidTenant_WritesKeyAndMatchingEntry()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = ApiKeyCommand.Run(["new-api-key", "acme"], output, error);

        Assert.Equal(0, exitCode);
        var text = output.ToString();
        var newLine = text.IndexOf('\n');
        var key = text[..newLine].TrimEnd('\r');
        Assert.StartsWith("sp_", key, StringComparison.Ordinal);
        Assert.Equal(46, key.Length);

        var entry = JsonSerializer.Deserialize<ApiKeyEntry>(text[(newLine + 1)..])!;
        Assert.Equal("acme", entry.TenantId);
        Assert.Equal(ApiKeyHasher.Hash(key), entry.Sha256);
        Assert.StartsWith("acme-", entry.Name, StringComparison.Ordinal);
        Assert.Equal(ApiKeyRole.Tickets, entry.Role);
        Assert.Contains("\"Role\": \"Tickets\"", text, StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Theory]
    [InlineData("RefundApprover", ApiKeyRole.RefundApprover)]
    [InlineData("Tickets", ApiKeyRole.Tickets)]
    public void Run_WithRole_WritesEntryWithThatRole(string roleText, ApiKeyRole expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = ApiKeyCommand.Run(["new-api-key", "acme", "--role", roleText], output, error);

        Assert.Equal(0, exitCode);
        var text = output.ToString();
        var newLine = text.IndexOf('\n');
        var key = text[..newLine].TrimEnd('\r');
        Assert.Contains($"\"Role\": \"{roleText}\"", text, StringComparison.Ordinal);
        var entry = JsonSerializer.Deserialize<ApiKeyEntry>(text[(newLine + 1)..])!;
        Assert.Equal(expected, entry.Role);
        Assert.Equal("acme", entry.TenantId);
        Assert.Equal(ApiKeyHasher.Hash(key), entry.Sha256);
        Assert.True(new ApiKeyOptionsValidator().Validate(null, new ApiKeyOptions { Keys = [entry] }).Succeeded);
        Assert.Equal(string.Empty, error.ToString());
    }

    public static TheoryData<string[]> InvalidRoleArgs => new(
        ["new-api-key", "acme", "--role", "Admin"],
        ["new-api-key", "acme", "--role", "refundapprover"],
        ["new-api-key", "acme", "--role", "1"],
        ["new-api-key", "acme", "--role", ""],
        ["new-api-key", "acme", "--role"],
        ["new-api-key", "acme", "--other", "RefundApprover"],
        ["new-api-key", "acme", "extra"],
        ["new-api-key", "acme", "--role", "RefundApprover", "extra"],
        ["new-api-key", "ACME", "--role", "RefundApprover"]);

    [Theory]
    [MemberData(nameof(InvalidRoleArgs))]
    public void Run_UnknownRoleOrExtraArguments_Returns1AndWritesUsageOnly(string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = ApiKeyCommand.Run(args, output, error);

        Assert.Equal(1, exitCode);
        Assert.Equal(string.Empty, output.ToString());
        Assert.StartsWith("Usage: new-api-key <tenant> [--role Tickets|RefundApprover]", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Run_ValidTenant_EntryPassesValidation()
    {
        using var output = new StringWriter();

        ApiKeyCommand.Run(["new-api-key", "acme"], output, TextWriter.Null);

        var text = output.ToString();
        var entry = JsonSerializer.Deserialize<ApiKeyEntry>(text[(text.IndexOf('\n') + 1)..])!;
        var result = new ApiKeyOptionsValidator().Validate(null, new ApiKeyOptions { Keys = [entry] });
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Run_TwoCalls_WriteDifferentKeys()
    {
        using var first = new StringWriter();
        using var second = new StringWriter();

        ApiKeyCommand.Run(["new-api-key", "acme"], first, TextWriter.Null);
        ApiKeyCommand.Run(["new-api-key", "acme"], second, TextWriter.Null);

        Assert.NotEqual(first.ToString(), second.ToString());
    }

    [Theory]
    [InlineData("ACME")]
    [InlineData("../x")]
    [InlineData("")]
    [InlineData("acme corp")]
    public void Run_InvalidTenant_Returns1AndWritesNothingToOutput(string tenant)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = ApiKeyCommand.Run(["new-api-key", tenant], output, error);

        Assert.Equal(1, exitCode);
        Assert.Equal(string.Empty, output.ToString());
        Assert.Contains("tenant", error.ToString(), StringComparison.Ordinal);
    }
}
