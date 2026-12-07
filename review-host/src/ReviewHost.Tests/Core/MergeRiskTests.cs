using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The merge risk (<see cref="MergeRiskBuilder"/>, <see cref="MergeRiskMarkdown"/>): every level rule and the precedence between them, the reasons for a tier
/// from a score and from a finding count, a check that did not run, AI and other findings that do not count, the line of report.md, the records and the
/// policy key <c>report.mergeRisk.enabled</c>.
/// </summary>
public class MergeRiskTests : IDisposable
{
    private const string Head = "0123456789abcdef0123456789abcdef01234567";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-merge-risk-{Guid.NewGuid():N}");

    public MergeRiskTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static readonly GateConfig MajorGate = new() { FailThreshold = Severity.Major, AdvisoryOnly = false };
    private static readonly GateConfig BlockerGate = new() { FailThreshold = Severity.Blocker, AdvisoryOnly = false };
    private static readonly GateConfig AdvisoryGate = new() { FailThreshold = Severity.Minor, AdvisoryOnly = true };

    private static Finding F(string id, Severity severity, string rule = "Custom-acme", string? plugin = "CustomRules", bool suppressed = false, bool secret = false) => new()
    {
        Id = id,
        Severity = severity,
        Rule = rule,
        Message = "A synthetic message.",
        File = "src/acme-orders-web/pricing.ts",
        Category = "Test",
        SourcePlugin = plugin,
        IsSuppressed = suppressed,
        IsSecret = secret
    };

    private static PrRiskMetricsSummary Tier(string tier, int? score = null, int findings = 0) => new() { RiskTier = tier, RiskScore = score, ActivePrRiskFindings = findings };

    private static PreMergeChecksSummary Checks(string title = "pass", string description = "pass", string workItem = "off") => new()
    {
        Checks =
        [
            new PreMergeCheckEntry("title", "PR title", "severity", title, "r"),
            new PreMergeCheckEntry("description", "PR description", "warning", description, "r"),
            new PreMergeCheckEntry("linked-work-item", "Linked work item", workItem == "off" ? "off" : "error", workItem, "r")
        ]
    };

    private static MergeRiskSummary Build(IReadOnlyList<Finding>? findings = null, GateConfig? gate = null, PrRiskMetricsSummary? tier = null,
        bool measured = true, PreMergeChecksSummary? checks = null, string? head = Head) =>
        MergeRiskBuilder.Build(findings ?? [], gate ?? MajorGate, null, tier ?? Tier("Low", 10), measured, checks ?? Checks(), head);

    private static string[] Codes(MergeRiskSummary risk) => risk.Reasons.Select(r => r.Code).ToArray();

    // --- Each rule gives its level ---

    [Fact]
    public void Nothing_GivesMinimal_WithTheTierAndNothingFoundReasons()
    {
        var risk = Build();
        Assert.Equal("Minimal", risk.Level);
        Assert.Equal(Head, risk.Sha);
        Assert.Equal(new[] { "risk-tier-low", "nothing-found" }, Codes(risk));
        Assert.Equal("PR risk tier is Low (score 10 of 100).", risk.Reasons[0].Text);
        Assert.Equal("No active finding above Info, and every pre-merge check passed or is off.", risk.Reasons[1].Text);
    }

    [Fact]
    public void InfoFindings_StillGiveMinimal()
    {
        Assert.Equal("Minimal", Build([F("i", Severity.Info)]).Level);
    }

    [Fact]
    public void MinorFindings_GiveLow()
    {
        var risk = Build([F("a", Severity.Minor), F("b", Severity.Minor)]);
        Assert.Equal("Low", risk.Level);
        Assert.Equal(new[] { "minor-findings", "risk-tier-low" }, Codes(risk));
        Assert.Equal("2 active Minor findings.", risk.Reasons[0].Text);
        Assert.Equal("1 active Minor finding.", Build([F("a", Severity.Minor)]).Reasons[0].Text);
    }

    [Fact]
    public void TierMedium_GivesModerate()
    {
        var risk = Build(tier: Tier("Medium", 64));
        Assert.Equal("Moderate", risk.Level);
        Assert.Equal(new[] { "risk-tier-medium" }, Codes(risk));
    }

    [Fact]
    public void AMajorFindingThatDoesNotBlock_GivesModerate()
    {
        var risk = Build([F("m", Severity.Major)], gate: BlockerGate);
        Assert.Equal("Moderate", risk.Level);
        Assert.Equal("major-findings", risk.Reasons[0].Code);
        Assert.Equal("1 active Major finding does not block the merge gate.", risk.Reasons[0].Text);
    }

    [Fact]
    public void ACheckWarning_GivesModerate()
    {
        var risk = Build(checks: Checks(description: "warning"));
        Assert.Equal("Moderate", risk.Level);
        Assert.Equal("check-warning", risk.Reasons[0].Code);
        Assert.Equal("The PR description check gave a warning.", risk.Reasons[0].Text);
    }

    [Fact]
    public void ACheckThatDidNotRun_GivesModerate_WithNothingElseApplying()
    {
        var risk = Build(checks: Checks(title: "not-run", description: "not-run", workItem: "not-run"));
        Assert.Equal("Moderate", risk.Level);
        Assert.Equal(new[] { "check-not-run", "check-not-run", "check-not-run", "risk-tier-low" }, Codes(risk));
        Assert.Equal("The PR description check did not run, so it decided nothing.", risk.Reasons[1].Text);
        Assert.Equal("The linked work item check did not run, so it decided nothing.", risk.Reasons[2].Text);
    }

    [Fact]
    public void ChecksThatAreOff_DoNotCount()
    {
        Assert.Equal("Minimal", Build(checks: Checks(title: "off", description: "off", workItem: "off")).Level);
    }

    [Fact]
    public void TierHigh_GivesHigh()
    {
        var risk = Build(tier: Tier("High", 90));
        Assert.Equal("High", risk.Level);
        Assert.Equal("PR risk tier is High (score 90 of 100).", risk.Reasons[0].Text);
    }

    [Fact]
    public void AFindingThatBlocksTheGate_GivesHigh()
    {
        var risk = Build([F("m", Severity.Major)], gate: MajorGate);
        Assert.Equal("High", risk.Level);
        Assert.Equal("blocking-findings", risk.Reasons[0].Code);
        Assert.Equal("1 active finding blocks the merge gate.", risk.Reasons[0].Text);
        Assert.Equal("2 active findings block the merge gate.", Build([F("m", Severity.Major), F("n", Severity.Major)]).Reasons[0].Text);
    }

    [Fact]
    public void ACheckThatFailed_GivesHigh()
    {
        var risk = Build(checks: Checks(title: "fail"));
        Assert.Equal("High", risk.Level);
        Assert.Equal("check-failed", risk.Reasons[0].Code);
        Assert.Equal("The PR title check failed, so it blocks the merge.", risk.Reasons[0].Text);
    }

    [Fact]
    public void ASecretFinding_GivesCritical()
    {
        var builtIn = Build([F("s", Severity.Minor, rule: "SecretScan", plugin: "SecretScan")]);
        Assert.Equal("Critical", builtIn.Level);
        Assert.Equal("1 active secret finding.", builtIn.Reasons[0].Text);
        var ingested = Build([F("g", Severity.Major, rule: "gitleaks.generic-api-key", plugin: "SarifIngest", secret: true)], gate: BlockerGate);
        Assert.Equal("Critical", ingested.Level);
        Assert.Equal("secret-findings", ingested.Reasons[0].Code);
    }

    [Fact]
    public void ABlockerFinding_GivesCritical()
    {
        var risk = Build([F("b", Severity.Blocker)], gate: AdvisoryGate);
        Assert.Equal("Critical", risk.Level);
        Assert.Equal("1 active Blocker finding.", risk.Reasons[0].Text);
    }

    [Fact]
    public void APolicyLockFinding_GivesCritical()
    {
        var risk = Build([F("lock", Severity.Major, rule: OrgPolicyLayer.LockViolationRule, plugin: null)], gate: BlockerGate);
        Assert.Equal("Critical", risk.Level);
        Assert.Equal("policy-lock-findings", risk.Reasons[0].Code);
        Assert.StartsWith("1 active EIP-Policy-Lock finding: ", risk.Reasons[0].Text, StringComparison.Ordinal);
    }

    // --- Precedence and the order of reasons ---

    [Fact]
    public void TheHighestRuleWins_AndReasonsAreSortedByLevelThenByTheOrderOfTheRules()
    {
        var findings = new[]
        {
            F("minor", Severity.Minor),
            F("major", Severity.Major),
            F("blocker", Severity.Blocker),
            F("secret", Severity.Major, rule: "SecretScan", plugin: "SecretScan"),
        };
        var risk = Build(findings, gate: BlockerGate, tier: Tier("Medium", 70), checks: Checks(title: "fail", description: "warning", workItem: "not-run"));
        Assert.Equal("Critical", risk.Level);
        Assert.Equal(new[] { "secret-findings", "blocker-findings", "check-failed", "risk-tier-medium", "major-findings", "check-warning", "check-not-run", "minor-findings" }, Codes(risk));
    }

    [Theory]
    [InlineData("Minimal", null, "Low", "pass")]
    [InlineData("Low", Severity.Minor, "Low", "pass")]
    [InlineData("Moderate", Severity.Minor, "Medium", "pass")]
    [InlineData("Moderate", Severity.Minor, "Low", "warning")]
    [InlineData("High", Severity.Minor, "High", "warning")]
    [InlineData("High", Severity.Major, "Medium", "warning")]
    [InlineData("Critical", Severity.Blocker, "High", "fail")]
    public void TheLevelIsTheHighestThatAnyRuleGives(string expected, Severity? severity, string tier, string description)
    {
        var findings = severity is { } s ? new[] { F("f", s) } : Array.Empty<Finding>();
        Assert.Equal(expected, Build(findings, gate: MajorGate, tier: Tier(tier, 50), checks: Checks(description: description)).Level);
    }

    [Fact]
    public void EachFindingCountsOnce_UnderTheFirstRuleThatApplies()
    {
        // A secret Blocker counts as a secret only; a blocking Major counts as blocking only.
        var risk = Build([F("s", Severity.Blocker, rule: "SecretScan", plugin: "SecretScan"), F("m", Severity.Major)], gate: MajorGate);
        Assert.Equal(new[] { "secret-findings", "blocking-findings", "risk-tier-low" }, Codes(risk));
    }

    // --- The tier reason names its source ---

    [Fact]
    public void TheTierReason_NamesTheScore_OrTheFindingCountWithoutAScore()
    {
        Assert.Equal("PR risk tier is Medium (score 64 of 100).", Build(tier: Tier("Medium", 64)).Reasons[0].Text);
        Assert.Equal("PR risk tier is Medium (2 PR risk findings; no score).", Build(tier: Tier("Medium", null, 2)).Reasons[0].Text);
        Assert.Equal("PR risk tier is High (4 PR risk findings; no score).", Build(tier: Tier("High", null, 4)).Reasons[0].Text);
        Assert.Equal("PR risk tier is Low (1 PR risk finding; no score).", Build(tier: Tier("Low", null, 1)).Reasons[0].Text);
    }

    [Fact]
    public void TheTierFromTheBuilder_GivesTheSameReasons()
    {
        // Without an aggregated result the tier comes from the count of active PrRisk findings (PrRiskMetricsBuilder).
        var prRisk = Enumerable.Range(0, 2).Select(i => F($"PrRisk-Signal{i}", Severity.Info, rule: "PrRisk", plugin: "PrRisk")).ToList();
        var counted = PrRiskMetricsBuilder.Build(prRisk, 3, 40);
        Assert.Equal("PR risk tier is Medium (2 PR risk findings; no score).", Build(prRisk, tier: counted).Reasons[0].Text);
        var scored = PrRiskMetricsBuilder.Build([], 3, 40, new AggregatedRiskResult { RiskScore = 87, RiskTier = "High" });
        Assert.Equal("PR risk tier is High (score 87 of 100).", Build(tier: scored).Reasons[0].Text);
    }

    [Fact]
    public void WhenPrRiskWasNotMeasured_TheTierDoesNotCount_AndTheReasonSaysSo()
    {
        var risk = Build(tier: Tier("High", 95), measured: false);
        Assert.Equal("Minimal", risk.Level);
        Assert.Equal(new[] { "nothing-found", "risk-not-measured" }, Codes(risk));
        Assert.Contains(" PR risk was not measured. Why: 1. No active finding above Info", MergeRiskMarkdown.Line(risk), StringComparison.Ordinal);
    }

    // --- Findings that do not count ---

    [Fact]
    public void AiFindings_AreIgnored()
    {
        var ai = new[]
        {
            F("ai-1", Severity.Blocker, rule: "AICodeReview", plugin: AIPluginNames.AICodeReview),
            F("ai-2", Severity.Major, rule: "ReasoningStub", plugin: AIPluginNames.ReasoningStub),
        };
        Assert.Equal("Minimal", Build(ai).Level);
    }

    [Fact]
    public void SuppressedConfigurationAndPrHygieneFindings_AreIgnored()
    {
        var findings = new[]
        {
            F("suppressed", Severity.Blocker, suppressed: true),
            F("config", Severity.Major, rule: GateLogic.ConfigurationRule, plugin: null),
            F("PrHygiene-TitleTooShort", Severity.Major, rule: PrHygieneSkill.TitleRule, plugin: PrHygieneSkill.PluginName),
        };
        Assert.Equal("Minimal", Build(findings).Level);
    }

    [Fact]
    public void UnderAnAdvisoryGate_NothingBlocks_SoFindingsCountBySeverity()
    {
        var risk = Build([F("m", Severity.Major)], gate: AdvisoryGate, checks: Checks());
        Assert.Equal("Moderate", risk.Level);
        Assert.Equal("major-findings", risk.Reasons[0].Code);
    }

    [Fact]
    public void AnAdvisoryOnlyPlugin_DoesNotBlock_SoItsFindingCountsBySeverity()
    {
        var risk = MergeRiskBuilder.Build([F("m", Severity.Major, plugin: "CustomRules")], MajorGate, new HashSet<string> { "CustomRules" }, Tier("Low", 5), true, Checks(), Head);
        Assert.Equal("Moderate", risk.Level);
    }

    // --- The commit ---

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF01234567")]
    [InlineData("0123456789abcdef0123456789abcdef01234567\nmerge-risk=Low")]
    public void AHeadThatIsNotAFullSha_GivesNoSha(string? head)
    {
        var risk = Build(head: head);
        Assert.Null(risk.Sha);
        Assert.Contains("for an unknown commit (the run had no head commit SHA).", MergeRiskMarkdown.Line(risk), StringComparison.Ordinal);
    }

    // --- The line ---

    [Fact]
    public void TheLine_NamesTheLevel_LinksTheShortSha_AndShowsTheTopThreeReasons()
    {
        var risk = Build([F("m", Severity.Major), F("n", Severity.Major)], gate: BlockerGate, tier: Tier("Medium", 64), checks: Checks(description: "warning", workItem: "not-run"));
        Assert.Equal(4, risk.Reasons.Count);
        Assert.Equal(
            "**Merge risk: Moderate** (a normal review is needed), for commit [`0123456`](https://github.com/acme-co/acme-orders-web/commit/" + Head + "). "
            + "Why: 1. PR risk tier is Medium (score 64 of 100). 2. 2 active Major findings do not block the merge gate. 3. The PR description check gave a warning.",
            MergeRiskMarkdown.Line(risk, "https://github.com/acme-co/acme-orders-web/commit/"));
    }

    [Fact]
    public void TheLine_WithoutALink_GivesTheFullSha()
    {
        Assert.StartsWith("**Merge risk: Minimal** (nothing found), for commit `0123456` (full SHA `" + Head + "`). Why: 1. PR risk tier is Low",
            MergeRiskMarkdown.Line(Build()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Critical", "do not merge")]
    [InlineData("High", "merge only after a careful review")]
    [InlineData("Moderate", "a normal review is needed")]
    [InlineData("Low", "a light review is enough")]
    [InlineData("Minimal", "nothing found")]
    public void EachLevel_HasItsPlainMeaning(string level, string meaning)
    {
        Assert.StartsWith($"**Merge risk: {level}** ({meaning})", MergeRiskMarkdown.Line(new MergeRiskSummary { Level = level, Sha = Head }), StringComparison.Ordinal);
    }

    [Fact]
    public void TheLine_NeverShowsALevelItDoesNotKnow()
    {
        var line = MergeRiskMarkdown.Line(new MergeRiskSummary { Level = "<img src=x>", Sha = Head });
        Assert.StartsWith("**Merge risk: unknown** (unknown level)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportMd_HasTheLineBetweenItsMarkers_AfterTheHeader_AndBeforeThePreMergeChecks()
    {
        var dir = Path.Combine(_dir, "report");
        var checks = new PreMergeCheckList([new PreMergeCheck(PreMergeChecksBuilder.TitleCheck, PreMergeCheckResult.Pass, "The title meets the policy.")]);
        var metadata = new ArtifactMetadata { RunId = "1001", Repository = "acme-co/acme-orders-web", PullRequestNumber = 7, HeadSha = Head, PreMergeChecks = checks };
        var risk = Build();
        ArtifactWriter.Write(dir, [], metadata, mergeRisk: risk, commitUrlPrefix: "https://github.com/acme-co/acme-orders-web/commit/");
        var lines = File.ReadAllLines(Path.Combine(dir, "report.md"));
        var pr = Array.IndexOf(lines, "**PR:** #7");
        var start = Array.IndexOf(lines, MergeRiskMarkdown.StartMarker);
        var checksAt = Array.FindIndex(lines, l => l.StartsWith("<summary><strong>Pre-merge checks", StringComparison.Ordinal));
        Assert.True(pr > 0 && start > pr && checksAt > start, string.Join("\n", lines));
        Assert.Equal(MergeRiskMarkdown.Line(risk, "https://github.com/acme-co/acme-orders-web/commit/"), lines[start + 1]);
        Assert.Equal(MergeRiskMarkdown.EndMarker, lines[start + 2]);
        Assert.DoesNotContain("Merge risk", File.ReadAllText(Path.Combine(dir, "findings.json")), StringComparison.Ordinal);

        ArtifactWriter.Write(dir, [], metadata);
        Assert.DoesNotContain("Merge risk", File.ReadAllText(Path.Combine(dir, "report.md")), StringComparison.Ordinal);
    }

    // --- The records ---

    [Fact]
    public void RunSummaryAndDashboardRecord_CarryTheMergeRisk_OrNull()
    {
        var risk = Build([F("a", Severity.Minor)]);
        var summary = RunSummaryWriter.Build([F("a", Severity.Minor)], new ArtifactMetadata { HeadSha = Head }, gatePassed: true, mergeRisk: risk);
        RunSummaryWriter.Write(_dir, summary);
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "run-summary.json"))))
        {
            var written = doc.RootElement.GetProperty("MergeRisk");
            Assert.Equal("Low", written.GetProperty("Level").GetString());
            Assert.Equal(Head, written.GetProperty("Sha").GetString());
            Assert.Equal(new[] { "minor-findings", "risk-tier-low" }, written.GetProperty("Reasons").EnumerateArray().Select(r => r.GetProperty("Code").GetString()).ToArray());
        }
        var record = DashboardRecordWriter.Build(summary, [], advisory: false, includeDetails: false);
        Assert.Equal("Low", record.MergeRisk!.Level);
        Assert.Equal(Head, record.MergeRisk.Sha);
        Assert.Equal("1.1", DashboardRecordWriter.SchemaVersion);

        var off = RunSummaryWriter.Build([], null, gatePassed: true);
        Assert.Null(off.MergeRisk);
        Assert.Null(DashboardRecordWriter.Build(off, [], advisory: false, includeDetails: false).MergeRisk);
        Assert.Equal("1.10", off.SchemaVersion);
    }

    // --- The policy key ---

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public void MergeRiskSwitch_IsOnByDefault_AndOffOnlyWhenSetToFalse()
    {
        Assert.True(PolicyLoader.LoadReportMergeRisk(Path.Combine(_dir, "missing.yml")).Enabled);
        Assert.True(PolicyLoader.LoadReportMergeRisk("").Enabled);
        Assert.True(PolicyLoader.LoadReportMergeRisk(Write("gate:\n  failThreshold: Major\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportMergeRisk(Write("report:\n  mergeRisk: {}\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportMergeRisk(Write("report:\n  mergeRisk:\n    enabled: true\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportMergeRisk(Write("report:\n  mergeRisk:\n    enabled: false\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportMergeRisk(Write("report:\n  mergeRisk:\n    enabled: off\n")).Enabled);
    }

    [Fact]
    public void MergeRiskSwitch_AnUnrecognisedValue_StaysOn_WithOneWarning_AndTheKeyIsKnown()
    {
        var path = Write("report:\n  mergeRisk:\n    enabled: maybe\n");
        Assert.True(PolicyLoader.LoadReportMergeRisk(path).Enabled);
        Assert.Equal("report.mergeRisk.enabled: 'maybe' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
        Assert.Empty(ReviewHost.PolicyDiagnostics.StructureWarnings(Write("report:\n  mergeRisk:\n    enabled: false\n")));
    }
}
