using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Agent;

namespace SupportPilot.AgentWorker.Tests.Agent;

/// <summary>
/// Parses the McpServer's built argument list the way its host does (the command-line configuration provider), so a
/// configured argument can never hand the child another tenant or requester than the ticket's.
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

        // The attack: the trailing switch swallows the appended --Ticket:TenantId, so the bare value would win.
        var parsed = Parse(new McpServerLaunchOptions { Command = "dotnet", Arguments = arguments });
        Assert.Equal("other", parsed["Ticket:TenantId"]);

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

        Assert.Contains(parsed["Ticket:TenantId"], new[] { Context.TenantId, null });
        Assert.Contains(parsed["Ticket:RequesterId"], new[] { Context.RequesterId, null });
    }

    [Fact]
    public void AcceptedArguments_WithTrailingSwitch_LeaveTheTenantUnset()
    {
        // Fails closed: the child has no tenant, so its own validation refuses to start.
        var parsed = Parse(new McpServerLaunchOptions { Command = "dotnet", Arguments = ["McpServer.dll", "--Connection-timeout"] });

        Assert.Null(parsed["Ticket:TenantId"]);
    }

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
