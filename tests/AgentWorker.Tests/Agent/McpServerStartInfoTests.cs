using SupportPilot.AgentWorker.Agent;

namespace SupportPilot.AgentWorker.Tests.Agent;

public class McpServerStartInfoTests
{
    private static readonly AgentTicketContext Context = new("acme", "usr-1001");

    private static readonly IReadOnlyDictionary<string, string?> Environment = new Dictionary<string, string?>
    {
        ["PATH"] = "/usr/bin",
        ["DOTNET_ROOT"] = "/opt/dotnet",
    };

    [Fact]
    public void Build_UsesArgumentListWithoutShell()
    {
        var options = new McpServerLaunchOptions { Command = "dotnet", Arguments = ["../McpServer/bin/Debug/net9.0/McpServer.dll"] };

        var startInfo = McpServerStartInfo.Build(options, Context, Environment);

        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.RedirectStandardInput);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
        Assert.True(startInfo.CreateNoWindow);
        Assert.Equal("", startInfo.Arguments);
        Assert.Equal("dotnet", startInfo.FileName);
        Assert.Equal(
            ["../McpServer/bin/Debug/net9.0/McpServer.dll", "--SupportPilot:ArgumentsEnd=1", "--Ticket:TenantId", "acme", "--Ticket:RequesterId", "usr-1001"],
            startInfo.ArgumentList);
        Assert.Equal("", startInfo.WorkingDirectory);
    }

    [Fact]
    public void Build_WithoutBaseArguments_HasOnlyTheTicketContext()
    {
        var startInfo = McpServerStartInfo.Build(
            new McpServerLaunchOptions { Command = @"C:\tools\McpServer.exe", WorkingDirectory = @"C:\tools" }, Context, Environment);

        Assert.Equal(@"C:\tools\McpServer.exe", startInfo.FileName);
        Assert.Equal(["--SupportPilot:ArgumentsEnd=1", "--Ticket:TenantId", "acme", "--Ticket:RequesterId", "usr-1001"], startInfo.ArgumentList);
        Assert.Equal(@"C:\tools", startInfo.WorkingDirectory);
    }

    [Fact]
    public void Build_KeepsEachArgumentSeparate()
    {
        string[] baseArguments = [@"C:\Program Files\x ""y"".dll", "--flag value", "a & b | c", "$(whoami)", ""];
        var options = new McpServerLaunchOptions { Command = @"C:\Program Files\dotnet\dotnet.exe", Arguments = baseArguments };

        var startInfo = McpServerStartInfo.Build(options, Context, Environment);

        Assert.Equal([.. baseArguments, "--SupportPilot:ArgumentsEnd=1", "--Ticket:TenantId", "acme", "--Ticket:RequesterId", "usr-1001"], startInfo.ArgumentList);
        Assert.Equal("", startInfo.Arguments);
        Assert.Equal(@"C:\Program Files\dotnet\dotnet.exe", startInfo.FileName);
    }

    [Fact]
    public void Build_EnvironmentIsOnlyTheGivenVariables()
    {
        // The test process has many variables (PATH, TEMP, ...); none may leak into the child.
        System.Environment.SetEnvironmentVariable("SUPPORTPILOT_TEST_LEAK", "leak");
        try
        {
            var startInfo = McpServerStartInfo.Build(new McpServerLaunchOptions { Command = "dotnet" }, Context, Environment);

            Assert.Equal(
                Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase),
                startInfo.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase));
            Assert.False(startInfo.Environment.ContainsKey("SUPPORTPILOT_TEST_LEAK"));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("SUPPORTPILOT_TEST_LEAK", null);
        }
    }

    [Fact]
    public void Build_EmptyEnvironment_GivesAnEmptyEnvironment()
    {
        var startInfo = McpServerStartInfo.Build(
            new McpServerLaunchOptions { Command = "dotnet" }, Context, new Dictionary<string, string?>());

        Assert.Empty(startInfo.Environment);
    }

    private const string MarketplacePassword = "SENTINEL-mcp-reader-pw";
    private const string Marketplace = "Host=db.internal;Database=supportpilot;Username=mcp_reader;Password=" + MarketplacePassword;

    [Fact]
    public void Build_PassesTheMarketplaceConnectionStringOnlyInTheEnvironment()
    {
        var options = new McpServerLaunchOptions
        {
            Command = "dotnet",
            Arguments = ["../McpServer/bin/Debug/net9.0/McpServer.dll"],
            MarketplaceConnectionString = Marketplace,
        };

        var startInfo = McpServerStartInfo.Build(options, Context, Environment);

        Assert.Equal(Marketplace, startInfo.Environment["ConnectionStrings__Marketplace"]);
        Assert.Equal(
            Environment.Append(KeyValuePair.Create("ConnectionStrings__Marketplace", (string?)Marketplace))
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase),
            startInfo.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(
            ["../McpServer/bin/Debug/net9.0/McpServer.dll", "--SupportPilot:ArgumentsEnd=1", "--Ticket:TenantId", "acme", "--Ticket:RequesterId", "usr-1001"],
            startInfo.ArgumentList);
        Assert.All(startInfo.ArgumentList, argument =>
        {
            Assert.DoesNotContain(MarketplacePassword, argument);
            Assert.DoesNotContain("ConnectionStrings", argument, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal("", startInfo.Arguments);
    }

    [Fact]
    public void Build_DefaultEnvironment_HasNoOtherSecretVariables()
    {
        // The worker's own settings as environment variables: none of them may reach the child.
        string[] leaks =
        [
            "ConnectionStrings__SupportPilotTestLeak", "Model__SupportPilotTestLeak", "Retrieval__SupportPilotTestLeak",
            "ApiKeys__SupportPilotTestLeak", "Ticket__SupportPilotTestLeak",
        ];
        foreach (var name in leaks)
        {
            System.Environment.SetEnvironmentVariable(name, "leak");
        }

        try
        {
            var options = new McpServerLaunchOptions { Command = "dotnet", MarketplaceConnectionString = Marketplace };

            var startInfo = McpServerStartInfo.Build(options, Context, McpServerEnvironment.Default());

            Assert.Equal(Marketplace, startInfo.Environment["ConnectionStrings__Marketplace"]);
            var names = startInfo.Environment.Keys.ToArray();
            Assert.Equal(
                ["ConnectionStrings__Marketplace"],
                names.Where(name => name.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase)));
            foreach (var prefix in new[] { "Model__", "Retrieval__", "ApiKeys__", "Ticket__" })
            {
                Assert.DoesNotContain(names, name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            }

            Assert.DoesNotContain(startInfo.ArgumentList, argument => argument.Contains(MarketplacePassword, StringComparison.Ordinal));
        }
        finally
        {
            foreach (var name in leaks)
            {
                System.Environment.SetEnvironmentVariable(name, null);
            }
        }
    }

    [Fact]
    public void Build_MarketplaceConnectionStringOverridesAnInheritedValue()
    {
        var environment = new Dictionary<string, string?> { ["PATH"] = "/usr/bin", ["ConnectionStrings__Marketplace"] = "Host=stale" };

        var startInfo = McpServerStartInfo.Build(
            new McpServerLaunchOptions { Command = "dotnet", MarketplaceConnectionString = Marketplace }, Context, environment);

        Assert.Equal(Marketplace, startInfo.Environment["ConnectionStrings__Marketplace"]);
    }
}
