namespace SupportPilot.Database.Tests;

public class XunitV3Tests
{
    [Fact]
    public void TestContext_IsAvailable_UnderXunitV3()
    {
        Assert.NotNull(TestContext.Current.Test);
    }
}
