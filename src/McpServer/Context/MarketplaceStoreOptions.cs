using Microsoft.Extensions.Options;
using Npgsql;

namespace SupportPilot.McpServer.Context;

/// <summary>
/// Where the server reads the shared refund ledger: <c>ConnectionStrings:Marketplace</c>, a least-privilege credential
/// (the <c>supportpilot_marketplace_reader</c> role) that the launching worker passes in through the environment.
/// </summary>
public sealed class MarketplaceStoreOptions
{
    public const string ConnectionStringName = "Marketplace";

    public string? ConnectionString { get; set; }
}

/// <summary>
/// Validates <see cref="MarketplaceStoreOptions"/>: the connection string is required and must parse as an Npgsql
/// connection string. Error messages name the key but never echo its value or a part of it.
/// </summary>
public sealed class MarketplaceStoreOptionsValidator : IValidateOptions<MarketplaceStoreOptions>
{
    public const string ConnectionStringKey = "ConnectionStrings:" + MarketplaceStoreOptions.ConnectionStringName;

    public ValidateOptionsResult Validate(string? name, MarketplaceStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return ValidateOptionsResult.Fail($"{ConnectionStringKey} is required.");
        }

        return IsNpgsqlConnectionString(options.ConnectionString)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{ConnectionStringKey} must be a valid PostgreSQL connection string.");
    }

    /// <summary>Whether <paramref name="value"/> parses as an Npgsql connection string. The parser's message is dropped.</summary>
    public static bool IsNpgsqlConnectionString(string value)
    {
        try
        {
            _ = new NpgsqlConnectionStringBuilder(value);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }
}
