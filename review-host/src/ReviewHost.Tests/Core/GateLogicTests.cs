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

    [Theory]
    [InlineData("AICodeReview")]
    [InlineData("ReasoningStub")]
    [InlineData("aicodereview")]
    public void AIFinding_Blocker_NeverGates_WithNoPluginsSection(string plugin)
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
        var findings = new[] { MakeFinding(Severity.Blocker, plugin) };
        Assert.True(GateLogic.Passes(findings, gate));
        Assert.True(GateLogic.Passes(findings, gate, new HashSet<string>()));
    }

    [Fact]
    public void AIFinding_Blocker_NeverGates_WhenPolicyDeclaresAdvisoryOnlyFalse()
    {
        var yaml = "gate:\n  advisoryOnly: false\nplugins:\n  AICodeReview:\n    advisoryOnly: false\n";
        var path = Path.Combine(Path.GetTempPath(), $"eip-gate-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        try
        {
            var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
            var names = PolicyLoader.LoadAdvisoryOnlyPluginNames(path);
            var findings = new[] { MakeFinding(Severity.Blocker, "AICodeReview") };
            Assert.True(GateLogic.Passes(findings, gate, names));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DeterministicBlocker_StillFails_AlongsideAIFinding()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
        var findings = new[]
        {
            MakeFinding(Severity.Blocker, "AICodeReview"),
            MakeFinding(Severity.Blocker, "SecretScan")
        };
        Assert.False(GateLogic.Passes(findings, gate));
    }

    [Fact]
    public void DeterministicPlugin_AdvisoryOnlyStillApplies()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
        var findings = new[] { MakeFinding(Severity.Blocker, "SecretScan") };
        Assert.True(GateLogic.Passes(findings, gate, new HashSet<string> { "SecretScan" }));
    }

    [Fact]
    public void ConfigurationFinding_NeverGates_EvenAtInfoThreshold()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Info };
        var findings = new[] { MakeFinding(Severity.Info) with { Rule = GateLogic.ConfigurationRule } };
        Assert.True(GateLogic.Passes(findings, gate));
    }

    [Fact]
    public void DeterministicInfoFinding_Gates_AtInfoThreshold()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Info };
        var findings = new[] { MakeFinding(Severity.Info, "SecretScan") };
        Assert.False(GateLogic.Passes(findings, gate));
    }

    [Fact]
    public void NoActiveFindings_Passes_AtInfoThreshold()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Info };
        Assert.True(GateLogic.Passes(Array.Empty<Finding>(), gate));
    }

    [Fact]
    public void IsGating_FalseForAiConfigAndAdvisoryOnlyPlugins_TrueOtherwise()
    {
        var advisory = new HashSet<string> { "TestExpectation" };
        Assert.False(GateLogic.IsGating(MakeFinding(Severity.Blocker, AIPluginNames.AICodeReview), advisory));
        Assert.False(GateLogic.IsGating(MakeFinding(Severity.Blocker) with { Rule = GateLogic.ConfigurationRule }, advisory));
        Assert.False(GateLogic.IsGating(MakeFinding(Severity.Blocker, "TestExpectation"), advisory));
        Assert.True(GateLogic.IsGating(MakeFinding(Severity.Blocker, "SecretScan"), advisory));
        Assert.True(GateLogic.IsGating(MakeFinding(Severity.Blocker), advisory));
        Assert.True(GateLogic.IsGating(MakeFinding(Severity.Blocker, "TestExpectation")));
    }

    [Theory]
    [InlineData("SecretScan", false)]
    [InlineData("TestExpectation", true)]
    [InlineData(null, false)]
    public void Passes_AgreesWithIsGating(string? plugin, bool advisoryOnly)
    {
        var advisory = new HashSet<string> { "TestExpectation" };
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker };
        var f = MakeFinding(Severity.Blocker, plugin);
        Assert.Equal(advisoryOnly, !GateLogic.IsGating(f, advisory));
        Assert.Equal(advisoryOnly, GateLogic.Passes(new[] { f }, gate, advisory));
    }

    [Fact]
    public void NewFindingsOnly_IgnoresExistingFindings()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Major, NewFindingsOnly = true };
        var existing = MakeFinding(Severity.Blocker) with { Status = FindingStatus.Existing };
        Assert.True(GateLogic.Passes(new[] { existing }, gate));
        Assert.False(GateLogic.Passes(new[] { existing, MakeFinding(Severity.Major) with { Status = FindingStatus.New } }, gate));
    }

    [Fact]
    public void NewFindingsOnly_TreatsAMissingStatusAsNew()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Major, NewFindingsOnly = true };
        Assert.False(GateLogic.Passes(new[] { MakeFinding(Severity.Blocker) }, gate));
    }

    [Fact]
    public void ExistingFindingsStillGate_WhenNewFindingsOnlyIsOff()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Major };
        Assert.False(GateLogic.Passes(new[] { MakeFinding(Severity.Blocker) with { Status = FindingStatus.Existing } }, gate));
    }

    [Fact]
    public void NewFindingsOnly_KeepsTheAiAndConfigurationInvariants()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Info, NewFindingsOnly = true };
        var ai = MakeFinding(Severity.Blocker, AIPluginNames.AICodeReview) with { Status = FindingStatus.New };
        var config = MakeFinding(Severity.Blocker) with { Rule = GateLogic.ConfigurationRule, Status = FindingStatus.New };
        var suppressed = MakeFinding(Severity.Blocker) with { IsSuppressed = true, Status = FindingStatus.New };
        Assert.True(GateLogic.Passes(new[] { ai, config, suppressed }, gate));
        Assert.True(GateLogic.Passes(new[] { MakeFinding(Severity.Blocker, "TestExpectation") with { Status = FindingStatus.New } }, gate, new HashSet<string> { "TestExpectation" }));
    }

    [Fact]
    public void NewFindingsOnly_AdvisoryOnlyStillAlwaysPasses()
    {
        var gate = new GateConfig { AdvisoryOnly = true, NewFindingsOnly = true };
        Assert.True(GateLogic.Passes(new[] { MakeFinding(Severity.Blocker) }, gate));
    }

    [Fact]
    public void NewFindingsOnly_NeverExemptsSecretScanFindings()
    {
        var gate = new GateConfig { AdvisoryOnly = false, FailThreshold = Severity.Blocker, NewFindingsOnly = true };
        var secret = MakeFinding(Severity.Blocker, "SecretScan") with { Status = FindingStatus.Existing };
        Assert.False(GateLogic.Passes(new[] { secret }, gate));
        // The threshold still applies, and a different plugin's existing finding is still exempt.
        Assert.True(GateLogic.Passes(new[] { MakeFinding(Severity.Major, "SecretScan") with { Status = FindingStatus.Existing } }, gate));
        Assert.True(GateLogic.Passes(new[] { MakeFinding(Severity.Blocker, "PrRisk") with { Status = FindingStatus.Existing } }, gate));
        // Advisory-only plugin settings still win.
        Assert.True(GateLogic.Passes(new[] { secret }, gate, new HashSet<string> { "SecretScan" }));
    }
}
