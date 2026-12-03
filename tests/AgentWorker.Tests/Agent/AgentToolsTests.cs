using SupportPilot.AgentWorker.Agent;

namespace SupportPilot.AgentWorker.Tests.Agent;

public class AgentToolsTests
{
    [Fact]
    public void IssueRefund_IsNotAModelTool()
    {
        // The McpServer lists issue_refund, but the model must not see it until a reviewed change adds it here.
        Assert.False(AgentTools.IsModelTool("issue_refund"));
        Assert.False(AgentTools.IsAllowed("issue_refund"));
        Assert.DoesNotContain("issue_refund", AgentTools.ModelTools);
    }

    [Fact]
    public void ModelTools_AreTheReadToolsAndPolicySearch()
    {
        Assert.Equal(["get_order", "get_payment", "get_user_history"], AgentTools.ReadTools);
        Assert.Equal(["get_order", "get_payment", "get_user_history", "search_policies"], AgentTools.ModelTools);
    }
}
