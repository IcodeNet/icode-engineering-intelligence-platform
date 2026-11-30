using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class GateLogicTests
{
    private static Finding MakeFinding(Severity severity, string? sourcePlugin = null) => new()
    {
        Id = "test", Severity = severity, Rule = "TestRule",
        Message = "msg", File = "f.cs", Category = "Test",
        SourcePlugin = sourcePlugin
    };

    [Fact]
    public void AdvisoryOnly_AlwaysPasses_EvenWithBlocker()
    {
        var gate = new GateConfig { AdvisoryOnly = true, FailThreshold = Severity.Blocker };
        var findings = new[] { MakeFinding(Severity.Blocker) };
        Assert.True(GateLogic.Passes(findings, gate));
    }

    [Fact]
    public void NonAdvisory_PassesWhenNoFindings()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
        Assert.True(GateLogic.Passes(Array.Empty<Finding>(), gate));
    }

    [Fact]
    public void NonAdvisory_PassesWhenWorstBelowThreshold()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
        var findings = new[] { MakeFinding(Severity.Major), MakeFinding(Severity.Minor) };
        Assert.True(GateLogic.Passes(findings, gate));
    }

    [Fact]
    public void NonAdvisory_FailsWhenWorstMeetsThreshold()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
        var findings = new[] { MakeFinding(Severity.Blocker) };
        Assert.False(GateLogic.Passes(findings, gate));
    }

    [Fact]
    public void NonAdvisory_FailsWhenWorstExceedsThreshold()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Major };
        var findings = new[] { MakeFinding(Severity.Blocker) };
        Assert.False(GateLogic.Passes(findings, gate));
    }

    [Theory]
    [InlineData(Severity.Info)]
    [InlineData(Severity.Minor)]
    [InlineData(Severity.Major)]
    public void NonAdvisory_FailsWhenWorstEqualsThreshold(Severity threshold)
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = threshold };
        var findings = new[] { MakeFinding(threshold) };
        Assert.False(GateLogic.Passes(findings, gate));
    }

    [Fact]
    public void WorstSeverity_EmptyFindings_ReturnsInfo()
    {
        Assert.Equal(Severity.Info, GateLogic.WorstSeverity(Array.Empty<Finding>()));
    }

    [Fact]
    public void WorstSeverity_ReturnsHighest()
    {
        var findings = new[] { MakeFinding(Severity.Info), MakeFinding(Severity.Major), MakeFinding(Severity.Minor) };
        Assert.Equal(Severity.Major, GateLogic.WorstSeverity(findings));
    }

    // --- Advisory-only plugin exclusion from gate ---

    [Fact]
    public void M14_AdvisoryOnlyPlugins_ExcludedFromGate_OnlyAdvisoryHasBlocker_Passes()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
        var findings = new[] { MakeFinding(Severity.Blocker, "ReasoningStub") };
        var advisoryOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ReasoningStub" };
        Assert.True(GateLogic.Passes(findings, gate, advisoryOnly));
    }

    [Fact]
    public void M14_AdvisoryOnlyPlugins_DeterministicBlocker_Fails()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
        var findings = new[]
        {
            MakeFinding(Severity.Blocker, "ArchitectureBoundary"),
            MakeFinding(Severity.Blocker, "ReasoningStub")
        };
        var advisoryOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ReasoningStub" };
        Assert.False(GateLogic.Passes(findings, gate, advisoryOnly));
    }

    [Fact]
    public void M14_AdvisoryOnlyPlugins_NullOrEmpty_BehaviorUnchanged()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
        var findings = new[] { MakeFinding(Severity.Blocker) };
        Assert.False(GateLogic.Passes(findings, gate, null));
        Assert.False(GateLogic.Passes(findings, gate, new HashSet<string>()));
    }
}
