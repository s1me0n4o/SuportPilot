using ModelContextProtocol.Client;
using SupportPilot.AgentWorker.Agent;

namespace SupportPilot.AgentWorker.Tests.Agent;

/// <summary>Sets process environment variables, so it never runs in parallel with other tests.</summary>
[CollectionDefinition(nameof(ProcessEnvironmentCollection), DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection;

[Collection(nameof(ProcessEnvironmentCollection))]
public class McpServerEnvironmentTests
{
    private static readonly string[] SecretVariables =
    [
        "Model__ApiKey",
        "Retrieval__ServiceToken",
        "ConnectionStrings__Postgres",
        "ConnectionStrings__RabbitMq",
        "ApiKeys__0__Hash",
        "Ticket__TenantId",
        "Ticket__RequesterId",
    ];

    [Fact]
    public void Default_ExcludesSecretsAndTicketVariables()
    {
        var saved = SecretVariables.Append(McpServerEnvironment.DotnetRootVariable)
            .ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in SecretVariables)
            {
                Environment.SetEnvironmentVariable(name, "SENTINEL-secret-value");
            }

            Environment.SetEnvironmentVariable(McpServerEnvironment.DotnetRootVariable, "/opt/sentinel-dotnet");

            var environment = McpServerEnvironment.Default();

            foreach (var name in SecretVariables)
            {
                Assert.DoesNotContain(environment.Keys, key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));
            }

            Assert.DoesNotContain(environment.Values, value => value is not null && value.Contains("SENTINEL", StringComparison.Ordinal));
            Assert.DoesNotContain(environment.Keys, key =>
                key.StartsWith("Model__", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("ApiKeys__", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("Ticket__", StringComparison.OrdinalIgnoreCase));

            // Exactly the SDK's curated set plus DOTNET_ROOT, nothing else.
            var expected = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
            expected[McpServerEnvironment.DotnetRootVariable] = "/opt/sentinel-dotnet";
            Assert.Equal(
                expected.OrderBy(pair => pair.Key, StringComparer.Ordinal),
                environment.OrderBy(pair => pair.Key, StringComparer.Ordinal));
            Assert.Contains(environment.Keys, key => string.Equals(key, "PATH", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            foreach (var (name, value) in saved)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    [Fact]
    public void Default_WithoutDotnetRoot_AddsNothing()
    {
        var saved = Environment.GetEnvironmentVariable(McpServerEnvironment.DotnetRootVariable);
        try
        {
            Environment.SetEnvironmentVariable(McpServerEnvironment.DotnetRootVariable, null);

            var environment = McpServerEnvironment.Default();

            Assert.False(environment.ContainsKey(McpServerEnvironment.DotnetRootVariable));
            Assert.Equal(StdioClientTransportOptions.GetDefaultEnvironmentVariables().Count, environment.Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable(McpServerEnvironment.DotnetRootVariable, saved);
        }
    }
}
