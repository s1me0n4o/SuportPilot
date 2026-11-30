using System.Text.RegularExpressions;
using SupportPilot.Shared;

namespace SupportPilot.Shared.Tests;

public class ServiceNamesTests
{
    private static readonly string[] AllNames =
    [
        ServiceNames.Gateway,
        ServiceNames.AgentWorker,
        ServiceNames.McpServer,
    ];

    public static TheoryData<string> Names => new(AllNames);

    [Theory]
    [MemberData(nameof(Names))]
    public void Name_IsNotEmpty(string name)
    {
        Assert.False(string.IsNullOrWhiteSpace(name));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Name_IsLowercaseKebabCase(string name)
    {
        Assert.Matches(new Regex("^[a-z]+(-[a-z]+)*$"), name);
    }

    [Fact]
    public void Names_AreDistinct()
    {
        Assert.Equal(AllNames.Length, AllNames.Distinct().Count());
    }

    [Fact]
    public void Names_HaveExpectedValues()
    {
        Assert.Equal("gateway", ServiceNames.Gateway);
        Assert.Equal("agent-worker", ServiceNames.AgentWorker);
        Assert.Equal("mcp-server", ServiceNames.McpServer);
    }
}
