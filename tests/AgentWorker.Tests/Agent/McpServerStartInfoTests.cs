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
            ["../McpServer/bin/Debug/net9.0/McpServer.dll", "--Ticket:TenantId", "acme", "--Ticket:RequesterId", "usr-1001"],
            startInfo.ArgumentList);
        Assert.Equal("", startInfo.WorkingDirectory);
    }

    [Fact]
    public void Build_WithoutBaseArguments_HasOnlyTheTicketContext()
    {
        var startInfo = McpServerStartInfo.Build(
            new McpServerLaunchOptions { Command = @"C:\tools\McpServer.exe", WorkingDirectory = @"C:\tools" }, Context, Environment);

        Assert.Equal(@"C:\tools\McpServer.exe", startInfo.FileName);
        Assert.Equal(["--Ticket:TenantId", "acme", "--Ticket:RequesterId", "usr-1001"], startInfo.ArgumentList);
        Assert.Equal(@"C:\tools", startInfo.WorkingDirectory);
    }

    [Fact]
    public void Build_KeepsEachArgumentSeparate()
    {
        string[] baseArguments = [@"C:\Program Files\x ""y"".dll", "--flag value", "a & b | c", "$(whoami)", ""];
        var options = new McpServerLaunchOptions { Command = @"C:\Program Files\dotnet\dotnet.exe", Arguments = baseArguments };

        var startInfo = McpServerStartInfo.Build(options, Context, Environment);

        Assert.Equal([.. baseArguments, "--Ticket:TenantId", "acme", "--Ticket:RequesterId", "usr-1001"], startInfo.ArgumentList);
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
}
