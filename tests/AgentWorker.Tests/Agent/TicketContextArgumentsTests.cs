using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Agent;

namespace SupportPilot.AgentWorker.Tests.Agent;

/// <summary>
/// Parses the McpServer's built argument list the way its host does (the command-line configuration provider), so a
/// configured argument can never hand the child another tenant or requester than the ticket's, not even through a trailing
/// switch that has no value.
/// </summary>
public class TicketContextArgumentsTests
{
    private const string RefusedMessage = "McpServer:Arguments must not set the ticket context.";

    private static readonly AgentTicketContext Context = new("acme", "usr-1001");

    private static readonly IReadOnlyDictionary<string, string?> Environment = new Dictionary<string, string?>();

    public static TheoryData<string[]> AcceptedArgumentLists => new()
    {
        Array.Empty<string>(),
        new[] { "McpServer.dll" },
        new[] { "McpServer.dll", "--Connection-timeout" },
        new[] { "McpServer.dll", "/Foo" },
        new[] { "McpServer.dll", "--Connection-timeout", "30" },
        new[] { "Tickets.json", "--Foo" },
        new[] { "--TicketsPath=x", "--Foo" },
        new[] { "TicketArchive:Path=x", "--Foo" },
        new[] { "--Logging:Category=Ticket:TenantId", "--Foo" },
        new[] { "SampleTicket:TenantId=docs", "--Foo" },
        new[] { "TicketContext:TenantId=other", "--Foo" },
    };

    [Fact]
    public void BareTenantWithTrailingSwitch_IsRefused()
    {
        string[] arguments = ["Ticket:TenantId=other", "--Foo"];

        // The attack: without the end-of-arguments marker, the trailing switch swallows the appended --Ticket:TenantId,
        // so the bare value wins.
        var unmarked = new ConfigurationBuilder()
            .AddCommandLine([.. arguments, "--Ticket:TenantId", Context.TenantId, "--Ticket:RequesterId", Context.RequesterId])
            .Build();
        Assert.Equal("other", unmarked["Ticket:TenantId"]);

        // The marker alone already keeps the ticket's tenant on the command line.
        Assert.Equal(Context.TenantId, Parse(new McpServerLaunchOptions { Command = "dotnet", Arguments = arguments })["Ticket:TenantId"]);

        using var provider = BuildProvider(arguments);
        var exception = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains(RefusedMessage, exception.Failures);
        Assert.DoesNotContain("other", exception.Message);
    }

    [Theory]
    [MemberData(nameof(AcceptedArgumentLists))]
    public void AcceptedArguments_NeverYieldAnotherTenant(string[] arguments)
    {
        using var provider = BuildProvider(arguments);
        provider.GetRequiredService<IStartupValidator>().Validate();
        var options = provider.GetRequiredService<IOptions<McpServerLaunchOptions>>().Value;

        var parsed = Parse(options);

        Assert.Equal(Context.TenantId, parsed["Ticket:TenantId"]);
        Assert.Equal(Context.RequesterId, parsed["Ticket:RequesterId"]);
    }

    [Theory]
    [InlineData("--Connection-timeout")]
    [InlineData("/Foo")]
    public void TrailingSwitchWithoutValue_TakesTheMarker_NotTheTenant(string trailingSwitch)
    {
        var parsed = Parse(new McpServerLaunchOptions { Command = "dotnet", Arguments = ["McpServer.dll", trailingSwitch] });

        Assert.Equal(McpServerStartInfo.ArgumentsEndArgument, parsed[trailingSwitch.TrimStart('-', '/')]);
        Assert.Equal(Context.TenantId, parsed["Ticket:TenantId"]);
        Assert.Equal(Context.RequesterId, parsed["Ticket:RequesterId"]);
    }

    [Fact]
    public void ContentRootFileWithTrailingSwitch_CannotSetAnotherTenant()
    {
        // The McpServer host (Host.CreateApplicationBuilder) honours --contentRoot and --environment and reads
        // appsettings*.json from the content root. The command line is its last source, so the ticket context it carries
        // must win over any such file.
        var contentRoot = Directory.CreateTempSubdirectory("supportpilot-mcp-args-");
        try
        {
            File.WriteAllText(
                Path.Combine(contentRoot.FullName, "appsettings.json"),
                """{ "Ticket": { "TenantId": "other", "RequesterId": "usr-9" } }""");
            string[] arguments = [$"--contentRoot={contentRoot.FullName}", "--environment=Production", "--Foo"];

            using var provider = BuildProvider(arguments);
            provider.GetRequiredService<IStartupValidator>().Validate();
            var options = provider.GetRequiredService<IOptions<McpServerLaunchOptions>>().Value;

            // Without the marker, the trailing switch swallows --Ticket:TenantId and the file's tenant wins.
            var unmarked = HostConfiguration(
                [.. arguments, "--Ticket:TenantId", Context.TenantId, "--Ticket:RequesterId", Context.RequesterId]);
            Assert.Equal("other", unmarked["Ticket:TenantId"]);

            var built = HostConfiguration([.. McpServerStartInfo.Build(options, Context, Environment).ArgumentList]);
            Assert.Equal(Context.TenantId, built["Ticket:TenantId"]);
            Assert.Equal(Context.RequesterId, built["Ticket:RequesterId"]);
        }
        finally
        {
            contentRoot.Delete(recursive: true);
        }
    }

    private static IConfiguration HostConfiguration(string[] args) =>
        Host.CreateApplicationBuilder(args).Configuration;

    private static IConfiguration Parse(McpServerLaunchOptions options) =>
        new ConfigurationBuilder().AddCommandLine([.. McpServerStartInfo.Build(options, Context, Environment).ArgumentList]).Build();

    private static ServiceProvider BuildProvider(string[] arguments)
    {
        var settings = AgentOptionsTests.ValidSettings();
        for (var index = 0; index < arguments.Length; index++)
        {
            settings[$"McpServer:Arguments:{index}"] = arguments[index];
        }

        return AgentOptionsTests.BuildProvider(settings);
    }
}
