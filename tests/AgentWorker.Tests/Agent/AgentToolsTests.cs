using SupportPilot.AgentWorker.Agent;

namespace SupportPilot.AgentWorker.Tests.Agent;

public class AgentToolsTests
{
    [Fact]
    public void ModelTools_IncludeIssueRefund()
    {
        Assert.Equal("issue_refund", AgentTools.IssueRefund);
        Assert.True(AgentTools.IsAllowed("issue_refund"));
        Assert.True(AgentTools.IsModelTool("issue_refund"));
        Assert.Equal(["get_order", "get_payment", "get_user_history", "issue_refund"], AgentTools.McpTools);
        Assert.Equal(["get_order", "get_payment", "get_user_history", "issue_refund", "search_policies"], AgentTools.ModelTools);
    }

    [Fact]
    public void ModelTools_AreTheMcpToolsAndPolicySearch()
    {
        Assert.Equal(["get_order", "get_payment", "get_user_history"], AgentTools.ReadTools);
        Assert.Equal([.. AgentTools.McpTools, AgentTools.SearchPolicies], AgentTools.ModelTools);
    }

    [Theory]
    [InlineData("search_policies")]
    [InlineData("ISSUE_REFUND")]
    [InlineData("escalate_ticket")]
    [InlineData("")]
    [InlineData(null)]
    public void IsAllowed_RejectsOtherNames(string? name)
    {
        Assert.False(AgentTools.IsAllowed(name));
    }
}
