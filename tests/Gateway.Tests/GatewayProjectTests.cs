namespace SupportPilot.Gateway.Tests;

public class GatewayProjectTests
{
    [Fact]
    public void Program_IsDefinedInTheGatewayAssembly()
    {
        Assert.Equal("Gateway", typeof(Program).Assembly.GetName().Name);
    }
}
