// Stub AI plugin runs and returns no findings.

using ReviewHost.Contracts;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

public class ReasoningStubPluginTests
{
    [Fact]
    public void Run_ReturnsEmptyList()
    {
        var plugin = new ReasoningStubPlugin();
        var context = new ReviewContext { RepoRoot = "/tmp", PolicyPath = "/tmp/policy.yml" };
        var findings = plugin.Run(context);
        Assert.NotNull(findings);
        Assert.Empty(findings);
    }

    [Fact]
    public void Name_IsReasoningStub()
    {
        var plugin = new ReasoningStubPlugin();
        Assert.Equal("ReasoningStub", plugin.Name);
    }

    [Fact]
    public void Implements_IAIReviewPlugin()
    {
        var plugin = new ReasoningStubPlugin();
        Assert.IsAssignableFrom<Contracts.IAIReviewPlugin>(plugin);
    }
}