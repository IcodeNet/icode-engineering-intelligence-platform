using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The <c>PreMergeChecks</c> object of run-summary.json (since schema 1.9; the scope check since 1.12): every check with its id, title, mode, result and reason, off checks included,
/// the same result and reason as the "Pre-merge checks" table, the <c>report.checkRuns.enabled</c> switch and its default, and no pull request text.
/// </summary>
public class PreMergeChecksSummaryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-pmcs-{Guid.NewGuid():N}");

    public PreMergeChecksSummaryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    private static readonly GateConfig MinorGate = new() { FailThreshold = Severity.Minor, AdvisoryOnly = false };

    private const string Modes = """
        prHygiene:
          title: { mode: error, minLength: 12 }
          description: { mode: warning, minLength: 30 }
          linkedWorkItem: { enabled: true }
        """;

    /// <summary>Runs the PrHygiene skill on the title and body, as the host does, and returns the policy, the findings and the summary.</summary>
    private (PrHygieneConfig Config, List<Finding> Findings, PreMergeChecksSummary Summary) Run(
        string policyYaml, string? title, string? body, bool checkRuns = false, string? status = "success")
    {
        var policy = Write(policyYaml);
        var config = PolicyLoader.LoadPrHygiene(policy);
        var findings = new PrHygieneSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = title, PrBody = body })
            .Select(f => f with { SourcePlugin = PrHygieneSkill.PluginName }).ToList();
        return (config, findings, PreMergeChecksBuilder.BuildSummary(config, findings, title, status, MinorGate, checkRuns));
    }

    [Fact]
    public void WithoutAPrHygieneSection_ListsEveryCheckAsOff_AndTheSwitchIsOff()
    {
        var (_, _, summary) = Run("gate:\n  failThreshold: Minor\n", "feat: add the order export", "Adds the order export.");
        Assert.False(summary.CheckRunsEnabled);
        Assert.Equal(new[] { "title", "description", "linked-work-item", "linked-issue", "scope", "docstrings" }, summary.Checks.Select(c => c.Id).ToArray());
        Assert.Equal(new[] { "PR title", "PR description", "Linked work item", "Linked issue state", "Changes in scope", "Docstring coverage" }, summary.Checks.Select(c => c.Title).ToArray());
        Assert.All(summary.Checks, c =>
        {
            Assert.Equal("off", c.Mode);
            Assert.Equal("off", c.Result);
            Assert.Equal(PreMergeCheckCodes.OffReason, c.Reason);
        });
    }

    [Fact]
    public void EachMode_IsWrittenAsItsCode_AndTheLegacyEnabledKeyIsSeverity()
    {
        var (_, _, summary) = Run(Modes, "feat(orders): add the order export", "Adds the order export for the back office, #42.");
        Assert.Equal(new[] { "error", "warning", "severity", "off", "off", "off" }, summary.Checks.Select(c => c.Mode).ToArray());
        Assert.All(summary.Checks.Where(c => c.Mode != "off"), c => Assert.Equal("pass", c.Result));
        Assert.Equal("off", Run("prHygiene:\n  title: { mode: off }\n", "feat: x", "y").Summary.Checks[0].Mode);
        Assert.Equal("off", Run("prHygiene:\n  title: { enabled: false }\n", "feat: x", "y").Summary.Checks[0].Mode);
    }

    [Fact]
    public void Results_FailWarningAndPass_MatchTheModes()
    {
        // The title is too short (error mode: fail), the description is too short (warning mode: warning), no work item is referenced (severity mode, Minor at a Minor threshold: fail).
        var (_, _, summary) = Run(Modes, "fix: typo", "Short.");
        Assert.Equal(new[] { "fail", "warning", "fail", "off", "off", "off" }, summary.Checks.Select(c => c.Result).ToArray());
        Assert.Equal("The title is shorter than the policy minimum, so it blocks the merge.", summary.Checks[0].Reason);
        Assert.Equal("The description is shorter than the policy minimum, but it does not block the merge.", summary.Checks[1].Reason);
        Assert.Equal("No issue or work item is referenced, so it blocks the merge.", summary.Checks[2].Reason);
    }

    [Fact]
    public void AnOnCheckThatDidNotRun_IsNotRun_AndAnOffCheckStaysOff()
    {
        var (_, _, noTitle) = Run("prHygiene:\n  title: { mode: error }\n", null, "Adds the order export.");
        Assert.Equal(new[] { "not-run", "off", "off", "off", "off", "off" }, noTitle.Checks.Select(c => c.Result).ToArray());
        Assert.Equal("No pull request title was available, so the rule did not run.", noTitle.Checks[0].Reason);

        var (_, _, timedOut) = Run("prHygiene:\n  title: { mode: error }\n", "feat: add the order export", "x", status: "timeout");
        Assert.Equal("not-run", timedOut.Checks[0].Result);
        Assert.Equal("The PrHygiene check timed out, so the rule was not evaluated.", timedOut.Checks[0].Reason);

        var (_, _, missing) = Run("prHygiene:\n  title: { mode: error }\n", "feat: add the order export", "x", status: null);
        Assert.Equal("not-run", missing.Checks[0].Result);
    }

    [Theory]
    [InlineData("fix: typo", "Short.")]
    [InlineData("feat(orders): add the order export", "Adds the order export for the back office, #42.")]
    [InlineData(null, null)]
    public void EveryCheckThatIsOn_HasTheResultAndReasonOfItsTableRow(string? title, string? body)
    {
        var (config, findings, summary) = Run(Modes, title, body);
        var rows = PreMergeChecksBuilder.Build(config, findings, title, "success", MinorGate)!.Checks;
        var on = summary.Checks.Where(c => c.Mode != "off").ToList();
        Assert.Equal(rows.Count, on.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            Assert.Equal(rows[i].Name, on[i].Title);
            Assert.Equal(PreMergeCheckCodes.Result(rows[i].Result), on[i].Result);
            Assert.Equal(rows[i].Why, on[i].Reason);
        }
    }

    [Fact]
    public void ASuppressedFinding_IsAWarning_AndAnAdvisoryGateNeverFails()
    {
        var policy = Write(Modes);
        var config = PolicyLoader.LoadPrHygiene(policy);
        var findings = new PrHygieneSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "fix: typo", PrBody = "Short, #42." })
            .Select(f => f with { SourcePlugin = PrHygieneSkill.PluginName }).ToList();

        var suppressed = findings.Select(f => f with { IsSuppressed = true, SuppressionSource = "policy" }).ToList();
        Assert.Equal("warning", PreMergeChecksBuilder.BuildSummary(config, suppressed, "fix: typo", "success", MinorGate, false).Checks[0].Result);

        var advisory = new GateConfig { FailThreshold = Severity.Minor, AdvisoryOnly = true };
        Assert.DoesNotContain(PreMergeChecksBuilder.BuildSummary(config, findings, "fix: typo", "success", advisory, false).Checks, c => c.Result == "fail");
    }

    [Fact]
    public void TheSwitch_IsCopiedAsGiven()
    {
        Assert.True(Run(Modes, "feat: add the order export", "x", checkRuns: true).Summary.CheckRunsEnabled);
        Assert.False(Run(Modes, "feat: add the order export", "x", checkRuns: false).Summary.CheckRunsEnabled);
    }

    [Fact]
    public void ThePullRequestText_NeverReachesTheRunSummary()
    {
        const string title = "fix: <img src=x onerror=alert(1)> @acme-co/platform";
        const string body = "SECRET-BODY-TEXT [link](https://example.invalid)";
        var (_, findings, summary) = Run(Modes, title, body);
        var dir = Path.Combine(_dir, "out");
        RunSummaryWriter.Write(dir, RunSummaryWriter.Build(findings, null, gatePassed: false, preMergeChecks: summary));
        var json = File.ReadAllText(Path.Combine(dir, "run-summary.json"));
        Assert.DoesNotContain("onerror", json, StringComparison.Ordinal);
        Assert.DoesNotContain("acme-co/platform", json, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-BODY-TEXT", json, StringComparison.Ordinal);
    }

    [Fact]
    public void RunSummary_WritesThePascalCaseObject_AndDefaultsToTheSwitchOffWithNoChecks()
    {
        var dir = Path.Combine(_dir, "summary");
        var (_, findings, summary) = Run(Modes, "fix: typo", "Short.", checkRuns: true);
        RunSummaryWriter.Write(dir, RunSummaryWriter.Build(findings, null, gatePassed: false, preMergeChecks: summary));
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "run-summary.json"))))
        {
            var root = doc.RootElement;
            Assert.Equal("1.16", root.GetProperty("SchemaVersion").GetString());
            var checks = root.GetProperty("PreMergeChecks");
            Assert.True(checks.GetProperty("CheckRunsEnabled").GetBoolean());
            var first = checks.GetProperty("Checks")[0];
            Assert.Equal(new[] { "Id", "Title", "Mode", "Result", "Reason" }, first.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.Equal("title", first.GetProperty("Id").GetString());
            Assert.Equal("fail", first.GetProperty("Result").GetString());
        }

        var bare = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true);
        Assert.NotNull(bare.PreMergeChecks);
        Assert.False(bare.PreMergeChecks!.CheckRunsEnabled);
        Assert.Empty(bare.PreMergeChecks.Checks);
    }

    [Fact]
    public void CheckRunsSwitch_IsOffByDefault_AndOnOnlyWhenSetToTrue()
    {
        Assert.False(PolicyLoader.LoadReportCheckRuns(Path.Combine(_dir, "missing.yml")).Enabled);
        Assert.False(PolicyLoader.LoadReportCheckRuns("").Enabled);
        Assert.False(PolicyLoader.LoadReportCheckRuns(Write("gate:\n  failThreshold: Major\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportCheckRuns(Write("report:\n  preMergeChecks:\n    enabled: true\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportCheckRuns(Write("report:\n  checkRuns: {}\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportCheckRuns(Write("report:\n  checkRuns:\n    enabled: false\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportCheckRuns(Write("report:\n  checkRuns:\n    enabled: true\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportCheckRuns(Write("report:\n  checkRuns:\n    enabled: on\n")).Enabled);
    }

    [Fact]
    public void CheckRunsSwitch_AnUnrecognisedValue_StaysOff_WithOneWarning_AndTheKeyIsKnown()
    {
        var path = Write("report:\n  checkRuns:\n    enabled: maybe\n");
        Assert.False(PolicyLoader.LoadReportCheckRuns(path).Enabled);
        Assert.Equal("report.checkRuns.enabled: 'maybe' is not a boolean; using false", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
        Assert.Empty(ReviewHost.PolicyDiagnostics.StructureWarnings(Write("report:\n  checkRuns:\n    enabled: true\n")));
    }

    [Fact]
    public void LinkedIssue_HasTheResultAndReasonOfItsRow()
    {
        var policy = Write("prHygiene:\n  linkedIssue: { mode: warning }\n");
        var config = PolicyLoader.LoadPrHygiene(policy);
        var unread = new LinkedIssueLookup
        {
            References = [new LinkedIssueCheck("#12", true, LinkedIssueStatus.NotChecked, ReasonCode: LinkedIssueReasons.ApiUnavailable)]
        };
        var findings = new PrHygieneSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "feat: x", PrBody = "Closes #12", LinkedIssues = unread })
            .Select(f => f with { SourcePlugin = PrHygieneSkill.PluginName }).ToList();
        var entry = PreMergeChecksBuilder.BuildSummary(config, findings, "feat: x", "success", MinorGate, false, null, unread).Checks[3];
        var row = PreMergeChecksBuilder.Build(config, findings, "feat: x", "success", MinorGate, null, unread)!.Checks.Single();
        Assert.Equal("linked-issue", entry.Id);
        Assert.Equal("warning", entry.Mode);
        Assert.Equal("not-run", entry.Result);
        Assert.Equal(row.Why, entry.Reason);
        Assert.Equal(PreMergeChecksBuilder.LinkedIssueUndecidedWhy, entry.Reason);
    }
}
