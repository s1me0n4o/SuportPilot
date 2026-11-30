namespace SupportPilot.Gateway.Tickets;

public static class ConfigurationExtensions
{
    /// <summary>
    /// Returns <c>ConnectionStrings:{name}</c>, or throws when it is missing or whitespace.
    /// The error names the key only, never any connection-string content.
    /// </summary>
    public static string GetRequiredConnectionString(this IConfiguration configuration, string name)
    {
        var value = configuration.GetConnectionString(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"The connection string 'ConnectionStrings:{name}' is not configured.");
        }

        return value;
    }
}
