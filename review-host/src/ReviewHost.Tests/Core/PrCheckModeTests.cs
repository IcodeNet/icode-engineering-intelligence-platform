using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The <c>mode</c> of the <c>prHygiene</c> rules (<c>off</c>, <c>warning</c>, <c>error</c>): the gate rule for <see cref="Finding.BlocksAtAnySeverity"/> in
/// <see cref="GateLogic.Blocks"/>, the mapping of the older <c>enabled</c> key, the policy validation, the findings the PrHygiene skill writes in each mode,
/// the Pre-merge checks rows, <c>blocksAtAnySeverity</c> in findings.json and the policy JSON Schema.
/// </summary>
public class PrCheckModeTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try
            {
                if (File.Exists(p))
                    File.Delete(p);
                else if (Directory.Exists(p))
                    Directory.Delete(p, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private string Policy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-mode-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    /// <summary>A gating run that fails only on Blocker, so an Info, Minor or Major finding passes it unless it blocks at any severity.</summary>
    private static readonly GateConfig BlockerGate = new() { FailThreshold = Severity.Blocker, AdvisoryOnly = false };

    private static Finding ErrorMode(Severity severity = Severity.Info) => new()
    {
        Id = PrHygieneSkill.TitleTooShortId,
        Severity = severity,
        Rule = PrHygieneSkill.TitleRule,
        Message = "m",
        File = "",
        Category = "Governance",
        SourcePlugin = PrHygieneSkill.PluginName,
        BlocksAtAnySeverity = true
    };

    // --- The gate rule ---

    [Theory]
    [InlineData(Severity.Info)]
    [InlineData(Severity.Minor)]
    [InlineData(Severity.Major)]
    [InlineData(Severity.Blocker)]
    public void ErrorMode_BlocksAGatingRun_AtAnySeverity(Severity severity)
    {
        var finding = ErrorMode(severity);
        Assert.True(GateLogic.Blocks(finding, BlockerGate));
        Assert.False(GateLogic.Passes(new[] { finding }, BlockerGate));
    }

    [Fact]
    public void ErrorMode_DoesNotBlock_UnderAnAdvisoryGate()
    {
        var advisory = BlockerGate with { AdvisoryOnly = true };
        Assert.False(GateLogic.Blocks(ErrorMode(Severity.Blocker), advisory));
        Assert.True(GateLogic.Passes(new[] { ErrorMode(Severity.Blocker) }, advisory));
    }

    [Fact]
    public void ErrorMode_DoesNotBlock_WhenSuppressed()
    {
        var suppressed = ErrorMode() with { IsSuppressed = true, SuppressionSource = "policy", SuppressionReason = "Agreed for this change." };
        Assert.False(GateLogic.Blocks(suppressed, BlockerGate));
        Assert.True(GateLogic.Passes(new[] { suppressed }, BlockerGate));
    }

    [Fact]
    public void ErrorMode_DoesNotBlock_WhenItIsNotGating()
    {
        // plugins.PrHygiene.advisoryOnly: true keeps the plugin's findings out of the gate, error mode included.
        var advisoryPlugins = new HashSet<string> { PrHygieneSkill.PluginName };
        Assert.False(GateLogic.IsGating(ErrorMode(), advisoryPlugins));
        Assert.False(GateLogic.Blocks(ErrorMode(), BlockerGate, advisoryPlugins));

        // A finding that is also marked advisory never gates.
        Assert.False(GateLogic.Blocks(ErrorMode() with { Advisory = true }, BlockerGate));
    }

    [Fact]
    public void ErrorMode_IsIndependentOfNewFindingsOnly()
    {
        var newOnly = BlockerGate with { NewFindingsOnly = true };
        Assert.True(GateLogic.Blocks(ErrorMode() with { Status = FindingStatus.Existing }, newOnly));
        Assert.True(GateLogic.Blocks(ErrorMode() with { Status = FindingStatus.New }, newOnly));
        Assert.True(GateLogic.Blocks(ErrorMode() with { Status = FindingStatus.Existing }, BlockerGate));
    }

    [Fact]
    public void WithoutTheMarker_AFindingIsJudgedAsBefore()
    {
        var plain = ErrorMode(Severity.Major) with { BlocksAtAnySeverity = false };
        Assert.False(GateLogic.Blocks(plain, BlockerGate));
        Assert.True(GateLogic.Blocks(plain, BlockerGate with { FailThreshold = Severity.Major }));
        Assert.False(GateLogic.Blocks(plain with { Status = FindingStatus.Existing }, BlockerGate with { FailThreshold = Severity.Major, NewFindingsOnly = true }));
    }

    [Fact]
    public void FailureMessage_NamesTheErrorModeRules_AndTheThresholdOnlyWhenASeverityFindingBlocks()
    {
        var description = ErrorMode() with { Id = PrHygieneSkill.DescriptionEmptyId, Rule = PrHygieneSkill.DescriptionRule };
        var bySeverity = ErrorMode(Severity.Blocker) with { Rule = "SecretScan", SourcePlugin = "SecretScan", BlocksAtAnySeverity = false };

        Assert.Equal("EIP gate failed: the pull request rule prHygiene.title in error mode (prHygiene.<rule>.mode: error, which blocks at any severity) reported a problem",
            GateLogic.FailureMessage(new[] { ErrorMode(), ErrorMode() }, BlockerGate, null, PrHygieneSkill.PolicyKeyOfRule));
        Assert.Equal("EIP gate failed: the pull request rules prHygiene.title, prHygiene.description in error mode (prHygiene.<rule>.mode: error, which blocks at any severity) reported a problem; and worst severity >= Blocker",
            GateLogic.FailureMessage(new[] { ErrorMode(), description, bySeverity }, BlockerGate, null, PrHygieneSkill.PolicyKeyOfRule));
        Assert.Equal("EIP gate failed: worst severity >= Blocker",
            GateLogic.FailureMessage(new[] { bySeverity, ErrorMode() with { IsSuppressed = true } }, BlockerGate, null, PrHygieneSkill.PolicyKeyOfRule));
        Assert.Null(PrHygieneSkill.PolicyKeyOfRule("SecretScan"));
        Assert.Equal("prHygiene.linkedWorkItem", PrHygieneSkill.PolicyKeyOfRule(PrHygieneSkill.WorkItemRule));
    }

    // --- The legacy mapping ---

    [Fact]
    public void WithoutMode_EnabledTrue_RunsTheRule_GatingBySeverity()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("""
            prHygiene:
              title: { enabled: true }
              description: { enabled: false }
            """));

        Assert.True(config.Title.Enabled);
        Assert.Equal(PrCheckMode.BySeverity, config.Title.Mode);
        Assert.False(config.Description.Enabled);
        Assert.False(config.LinkedWorkItem.Enabled);
        Assert.Empty(config.Warnings);
    }

    [Theory]
    [InlineData("off", false, PrCheckMode.BySeverity)]
    [InlineData("warning", true, PrCheckMode.Warning)]
    [InlineData("error", true, PrCheckMode.Error)]
    [InlineData("Error", true, PrCheckMode.Error)]
    [InlineData(" WARNING ", true, PrCheckMode.Warning)]
    public void Mode_AloneDecides(string mode, bool enabled, PrCheckMode expected)
    {
        var config = PolicyLoader.LoadPrHygiene(Policy($"""
            prHygiene:
              title: {"{"} mode: '{mode}' {"}"}
              description: {"{"} mode: '{mode}' {"}"}
              linkedWorkItem: {"{"} mode: '{mode}' {"}"}
            """));

        foreach (var (ruleEnabled, ruleMode) in new[] { (config.Title.Enabled, config.Title.Mode), (config.Description.Enabled, config.Description.Mode), (config.LinkedWorkItem.Enabled, config.LinkedWorkItem.Mode) })
        {
            Assert.Equal(enabled, ruleEnabled);
            if (enabled)
                Assert.Equal(expected, ruleMode);
        }
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void ModeAndEnabled_ThatAgree_RaiseNoNote()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("""
            prHygiene:
              title: { mode: error, enabled: true }
              description: { mode: off, enabled: false }
            """));

        Assert.Equal(PrCheckMode.Error, config.Title.Mode);
        Assert.False(config.Description.Enabled);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void ModeAndEnabled_ThatDisagree_ModeWins_AndTheConflictIsNamed()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("""
            prHygiene:
              title: { mode: error, enabled: false }
              description: { mode: off, enabled: true }
            """));

        Assert.True(config.Title.Enabled);
        Assert.Equal(PrCheckMode.Error, config.Title.Mode);
        Assert.False(config.Description.Enabled);
        Assert.Equal(2, config.Warnings.Count);
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.title: mode 'error' and enabled: false disagree; mode wins, so the rule is on", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.description: mode 'off' and enabled: true disagree; mode wins, so the rule is off", StringComparison.Ordinal));
    }

    [Fact]
    public void UnknownMode_IsReported_AndEnabledApplies()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("""
            prHygiene:
              title: { mode: strict, enabled: true }
              description: { mode: eror }
            """));

        Assert.True(config.Title.Enabled);
        Assert.Equal(PrCheckMode.BySeverity, config.Title.Mode);
        Assert.False(config.Description.Enabled);
        Assert.Equal(2, config.Warnings.Count);
        Assert.Contains("prHygiene.title.mode: 'strict' is not off, warning or error; ignored, so the rule runs because enabled is true, and its findings gate by their severity", config.Warnings);
        Assert.Contains("prHygiene.description.mode: 'eror' is not off, warning or error; ignored, so the rule is off because enabled is not true", config.Warnings);
    }

    [Fact]
    public void UnknownMode_WithEveryRuleOff_IsStillAnEipConfigFinding()
    {
        var policy = Policy("prHygiene:\n  title: { mode: eror }\n");
        var findings = new PrHygieneSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "feat: add the order export", PrBody = "" });

        var note = Assert.Single(findings);
        Assert.Equal(GateLogic.ConfigurationRule, note.Rule);
        Assert.Equal(Severity.Info, note.Severity);
        Assert.Contains("prHygiene.title.mode", note.Message);
        Assert.False(GateLogic.Blocks(note, BlockerGate with { FailThreshold = Severity.Info }));
    }

    [Fact]
    public void UnknownMode_IsCleanedBeforeItIsEchoed()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  title: { mode: \"err\\u200Bor\\nx\" }\n"));
        var warning = Assert.Single(config.Warnings);
        Assert.DoesNotContain("\u200B", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", warning, StringComparison.Ordinal);
    }

    // --- Validation ---

    [Fact]
    public void Validator_AcceptsMode_AndReportsAModeThatIsNotAString()
    {
        var known = Policy("""
            prHygiene:
              title: { mode: error, minLength: 10, severity: Minor }
              description: { mode: warning, requiredLines: ['## Summary'] }
              linkedWorkItem: { mode: off, enabled: false }
            """);
        Assert.Empty(PolicyValidator.Validate(known));

        var wrong = Policy("prHygiene:\n  title:\n    mode: { level: error }\n");
        Assert.Contains(PolicyValidator.Validate(wrong), w => w.Contains("prHygiene.title.mode", StringComparison.Ordinal));
    }

    // --- The findings of each mode ---

    private IReadOnlyList<Finding> Run(string mode) =>
        new PrHygieneSkill().Evaluate(new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = Policy($"prHygiene:\n  title: {{ {mode}, minLength: 40, severity: Info }}\n"),
            PrTitle = "fix",
            PrBody = ""
        }).Select(f => f with { SourcePlugin = PrHygieneSkill.PluginName }).ToList();

    [Fact]
    public void ErrorMode_FindingBlocksAtAnySeverity_AndFailsTheGate()
    {
        var finding = Assert.Single(Run("mode: error"));
        Assert.True(finding.BlocksAtAnySeverity);
        Assert.False(finding.Advisory);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.False(GateLogic.Passes(new[] { finding }, BlockerGate));
    }

    [Fact]
    public void WarningMode_FindingIsAdvisory_AndNeverBlocks()
    {
        var finding = Assert.Single(new PrHygieneSkill().Evaluate(new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = Policy("prHygiene:\n  title: { mode: warning, minLength: 40, severity: Blocker }\n"),
            PrTitle = "fix",
            PrBody = ""
        }));
        Assert.True(finding.Advisory);
        Assert.False(finding.BlocksAtAnySeverity);
        Assert.False(GateLogic.IsGating(finding));
        Assert.True(GateLogic.Passes(new[] { finding }, BlockerGate with { FailThreshold = Severity.Info }));
    }

    [Fact]
    public void LegacyEnabled_FindingGatesBySeverity()
    {
        var finding = Assert.Single(Run("enabled: true"));
        Assert.False(finding.BlocksAtAnySeverity);
        Assert.False(finding.Advisory);
        Assert.True(GateLogic.Passes(new[] { finding }, BlockerGate));
        Assert.False(GateLogic.Passes(new[] { finding }, BlockerGate with { FailThreshold = Severity.Info }));
    }

    [Fact]
    public void OffMode_WritesNoFinding()
    {
        Assert.Empty(Run("mode: off"));
    }

    // --- The Pre-merge checks rows use the same test ---

    [Fact]
    public void PreMergeChecks_ErrorModeFails_AndWarningModeWarns_WhateverTheThreshold()
    {
        var policy = Policy("""
            prHygiene:
              title: { mode: error, minLength: 40, severity: Info }
              description: { mode: warning, minLength: 0, severity: Blocker }
            """);
        var config = PolicyLoader.LoadPrHygiene(policy);
        var findings = new PrHygieneSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "fix", PrBody = "" })
            .Select(f => f with { SourcePlugin = PrHygieneSkill.PluginName }).ToList();

        var checks = PreMergeChecksBuilder.Build(config, findings, "fix", "success", BlockerGate)!;
        var title = checks.Checks.Single(c => c.Name == PreMergeChecksBuilder.TitleCheck);
        var description = checks.Checks.Single(c => c.Name == PreMergeChecksBuilder.DescriptionCheck);
        Assert.Equal(PreMergeCheckResult.Fail, title.Result);
        Assert.EndsWith("so it blocks the merge.", title.Why);
        Assert.Equal(PreMergeCheckResult.Warning, description.Result);
        Assert.EndsWith("but it does not block the merge.", description.Why);

        var advisory = PreMergeChecksBuilder.Build(config, findings, "fix", "success", BlockerGate with { AdvisoryOnly = true })!;
        Assert.All(advisory.Checks, c => Assert.Equal(PreMergeCheckResult.Warning, c.Result));
    }

    [Fact]
    public void ReviewDetails_NamesTheErrorModeRules_OnlyUnderAGatingGate()
    {
        var config = new ReviewRunConfiguration { Gate = new GateConfig { FailThreshold = Severity.Major, AdvisoryOnly = false }, ErrorModeRules = ["prHygiene.title", "prHygiene.linkedWorkItem"] };
        Assert.Contains("- Gate: fails on Major or above; also fails on any finding of `prHygiene.title`, `prHygiene.linkedWorkItem` (pull request rules in error mode, which block at any severity)",
            ReviewDetailsMarkdown.ConfigurationLines(config));
        Assert.Contains("- Gate: fails on Major or above", ReviewDetailsMarkdown.ConfigurationLines(config with { ErrorModeRules = [] }));
        Assert.DoesNotContain(ReviewDetailsMarkdown.ConfigurationLines(config with { Gate = config.Gate with { AdvisoryOnly = true } }), l => l.Contains("error mode", StringComparison.Ordinal));
    }

    [Fact]
    public void ErrorModeRuleKeys_ListOnlyTheRulesInErrorMode()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("""
            prHygiene:
              title: { mode: error }
              description: { mode: warning }
              linkedWorkItem: { mode: ERROR }
            """));
        Assert.Equal(new[] { "prHygiene.title", "prHygiene.linkedWorkItem" }, config.ErrorModeRuleKeys.ToArray());
        Assert.Empty(PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  title: { enabled: true }\n")).ErrorModeRuleKeys);
    }

    // --- findings.json and the schemas ---

    [Fact]
    public void FindingsJson_WritesBlocksAtAnySeverity_OnlyWhenTrue()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-mode-out-{Guid.NewGuid():N}");
        _tempPaths.Add(dir);
        ArtifactWriter.Write(dir, new[] { ErrorMode(), ErrorMode() with { Id = PrHygieneSkill.TitlePatternId, BlocksAtAnySeverity = false } });

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "findings.json")));
        Assert.Equal("1.7", doc.RootElement.GetProperty("schemaVersion").GetString());
        var findings = doc.RootElement.GetProperty("findings");
        Assert.True(findings[0].GetProperty("blocksAtAnySeverity").GetBoolean());
        Assert.False(findings[1].TryGetProperty("blocksAtAnySeverity", out _));
        Assert.False(findings[0].GetProperty("advisoryOnly").GetBoolean());
    }

    [Fact]
    public void FindingsSchema_DescribesBlocksAtAnySeverity_AsAnOptionalBoolean()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", "findings.schema.json")));
        Assert.Equal(ArtifactWriter.SchemaVersion, doc.RootElement.GetProperty("x-eip-schemaVersion").GetString());
        var item = doc.RootElement.GetProperty("$defs").GetProperty("finding");
        Assert.Equal("boolean", item.GetProperty("properties").GetProperty("blocksAtAnySeverity").GetProperty("type").GetString());
        if (item.TryGetProperty("required", out var required))
            Assert.DoesNotContain(required.EnumerateArray(), r => r.GetString() == "blocksAtAnySeverity");
    }

    [Fact]
    public void PolicySchema_ListsTheModes_OfEveryRule()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "policy", "policy.schema.json")));
        var rules = doc.RootElement.GetProperty("properties").GetProperty("prHygiene").GetProperty("properties");
        foreach (var rule in new[] { "title", "description", "linkedWorkItem" })
        {
            var mode = rules.GetProperty(rule).GetProperty("properties").GetProperty("mode");
            Assert.Equal("string", mode.GetProperty("type").GetString());
            var anyOf = mode.GetProperty("anyOf");
            // The enum gives editor completion in lower case; the pattern accepts any letter case, as the loader does.
            Assert.Equal(PolicyLoader.HygieneModeNames.ToArray(), anyOf[0].GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).ToArray());
            var pattern = anyOf[1].GetProperty("pattern").GetString()!;
            foreach (var accepted in new[] { "off", "Warning", "ERROR", " error " })
                Assert.Matches(pattern, accepted);
            foreach (var refused in new[] { "eror", "strict", "warnings", "" })
                Assert.DoesNotMatch(pattern, refused);
        }
    }
}
