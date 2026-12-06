using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>The "Pre-merge checks" block of report.md: structure, every result, the omitted block, hostile pull request text and cells, placement, and the gate test it shares.</summary>
public class PreMergeChecksTests : IDisposable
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
        var path = Path.Combine(Path.GetTempPath(), $"eip-pmc-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    private static readonly GateConfig MinorGate = new() { FailThreshold = Severity.Minor, AdvisoryOnly = false };

    private const string AllOn = """
        prHygiene:
          title: { enabled: true, minLength: 12, pattern: '^(feat|fix|docs|chore)(\([a-z0-9-]+\))?: .+' }
          description: { enabled: true, minLength: 30, severity: Info }
          linkedWorkItem: { enabled: true, patterns: ['ACME-[0-9]+'] }
        """;

    private static Finding Hygiene(string id, string rule, Severity severity = Severity.Minor) => new()
    {
        Id = id,
        Severity = severity,
        Rule = rule,
        Message = "m",
        File = "",
        Category = "Governance",
        Confidence = 1.0,
        SourcePlugin = PrHygieneSkill.PluginName
    };

    /// <summary>Runs the PrHygiene skill on the title and body, then builds and renders the block as the host does.</summary>
    private List<string> RunAndRender(string policyYaml, string? title, string? body, GateConfig gate, string? status = "success")
    {
        var policy = Policy(policyYaml);
        var findings = new PrHygieneSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = title, PrBody = body })
            .Select(f => f with { SourcePlugin = PrHygieneSkill.PluginName }).ToList();
        var checks = PreMergeChecksBuilder.Build(PolicyLoader.LoadPrHygiene(policy), findings, title, status, gate);
        var lines = new List<string>();
        PreMergeChecksMarkdown.AppendSection(lines, checks);
        return lines;
    }

    private static List<string> Rows(List<string> lines) => lines.Where(l => l.StartsWith("| ", StringComparison.Ordinal) && !l.StartsWith("| Check ", StringComparison.Ordinal)).ToList();

    [Fact]
    public void Block_IsCollapsed_WithTheBoldSummary_AndAThreeColumnTable()
    {
        var lines = RunAndRender(AllOn, "feat(orders): add the order export", "Adds the order export for the back office, ACME-42.", MinorGate);
        Assert.Equal("<details>", lines[0]);
        Assert.Equal("<summary><strong>Pre-merge checks (3 passed)</strong></summary>", lines[1]);
        Assert.Contains("| Check | Result | Why |", lines);
        Assert.Contains("|-------|--------|-----|", lines);
        Assert.Equal("</details>", lines[^2]);
        Assert.Equal("", lines[^1]);
        Assert.Equal(1, lines.Count(l => l == "<details>"));
        Assert.Equal(1, lines.Count(l => l == "</details>"));
        var rows = Rows(lines);
        Assert.Equal(new[] { "| PR title | pass | The title meets the policy minimum length and matches the title pattern. |",
            "| PR description | pass | The description meets the policy minimum length. |",
            "| Linked work item | pass | The title or description references an issue or work item. |" }, rows);
    }

    [Fact]
    public void EachResult_HasItsWordAndReason()
    {
        var gate = MinorGate;
        var config = new PrHygieneConfig
        {
            Title = new PrTitleRule { Enabled = true, MinLength = 10 },
            Description = new PrDescriptionRule { Enabled = true, MinLength = 0, RequiredLines = new[] { "## Summary", "## Tests" } },
            LinkedWorkItem = new PrLinkedWorkItemRule { Enabled = true }
        };
        var findings = new List<Finding>
        {
            Hygiene(PrHygieneSkill.TitleTooShortId, PrHygieneSkill.TitleRule),
            Hygiene(PrHygieneSkill.DescriptionMissingLineId, PrHygieneSkill.DescriptionRule, Severity.Info),
            Hygiene(PrHygieneSkill.DescriptionMissingLineId, PrHygieneSkill.DescriptionRule, Severity.Info),
        };
        var checks = PreMergeChecksBuilder.Build(config, findings, "short", "success", gate)!.Checks;

        Assert.Equal(PreMergeCheckResult.Fail, checks[0].Result);
        Assert.Equal("The title is shorter than the policy minimum, so it blocks the merge.", checks[0].Why);
        Assert.Equal(PreMergeCheckResult.Warning, checks[1].Result);
        Assert.Equal("The description lacks 2 required lines, but it does not block the merge.", checks[1].Why);
        Assert.Equal(PreMergeCheckResult.Pass, checks[2].Result);

        Assert.Equal("pass", PreMergeChecksMarkdown.ResultText(PreMergeCheckResult.Pass));
        Assert.Equal("fail", PreMergeChecksMarkdown.ResultText(PreMergeCheckResult.Fail));
        Assert.Equal("warning", PreMergeChecksMarkdown.ResultText(PreMergeCheckResult.Warning));
        Assert.Equal("not run", PreMergeChecksMarkdown.ResultText(PreMergeCheckResult.NotRun));
        Assert.Equal("Pre-merge checks (1 failed, 1 warning, 1 passed)", PreMergeChecksMarkdown.Summary(new PreMergeCheckList(checks)));
    }

    [Fact]
    public void AdvisoryGate_SuppressedFinding_AndAdvisoryPlugin_GiveWarnings()
    {
        var config = new PrHygieneConfig { Title = new PrTitleRule { Enabled = true } };
        var finding = Hygiene(PrHygieneSkill.TitlePatternId, PrHygieneSkill.TitleRule, Severity.Major);

        var advisory = PreMergeChecksBuilder.Build(config, [finding], "x", "success", MinorGate with { AdvisoryOnly = true })!.Checks.Single();
        Assert.Equal(PreMergeCheckResult.Warning, advisory.Result);

        var suppressed = PreMergeChecksBuilder.Build(config, [finding with { IsSuppressed = true }], "x", "success", MinorGate)!.Checks.Single();
        Assert.Equal(PreMergeCheckResult.Warning, suppressed.Result);
        Assert.Equal("The title does not match the policy title pattern, but the finding is suppressed.", suppressed.Why);

        var advisoryPlugin = PreMergeChecksBuilder.Build(config, [finding], "x", "success", MinorGate, new HashSet<string> { PrHygieneSkill.PluginName })!.Checks.Single();
        Assert.Equal(PreMergeCheckResult.Warning, advisoryPlugin.Result);

        var blocking = PreMergeChecksBuilder.Build(config, [finding], "x", "success", MinorGate)!.Checks.Single();
        Assert.Equal(PreMergeCheckResult.Fail, blocking.Result);
    }

    [Theory]
    [InlineData(null, "feat: x", "The PrHygiene check did not run, so the rule was not evaluated.")]
    [InlineData("timeout", "feat: x", "The PrHygiene check timed out, so the rule was not evaluated.")]
    [InlineData("failure", "feat: x", "The PrHygiene check failed, so the rule was not evaluated.")]
    [InlineData("success", null, "No pull request title was available, so the rule did not run.")]
    [InlineData("success", "  ", "No pull request title was available, so the rule did not run.")]
    public void NotRun_SaysWhy(string? status, string? title, string why)
    {
        var config = new PrHygieneConfig { Title = new PrTitleRule { Enabled = true }, LinkedWorkItem = new PrLinkedWorkItemRule { Enabled = true } };
        var finding = Hygiene(PrHygieneSkill.TitlePatternId, PrHygieneSkill.TitleRule);
        var checks = PreMergeChecksBuilder.Build(config, [finding], title, status, MinorGate)!;
        Assert.All(checks.Checks, c => Assert.Equal(PreMergeCheckResult.NotRun, c.Result));
        Assert.All(checks.Checks, c => Assert.Equal(why, c.Why));
        Assert.Equal("Pre-merge checks (2 not run)", PreMergeChecksMarkdown.Summary(checks));
    }

    [Fact]
    public void OnlyEnabledRules_HaveRows_AndNoRuleOn_OmitsTheBlock()
    {
        var lines = RunAndRender("prHygiene:\n  linkedWorkItem: { enabled: true }\n", "feat: add the order export", "", MinorGate);
        var row = Assert.Single(Rows(lines));
        Assert.StartsWith("| Linked work item | fail |", row);

        Assert.Null(PreMergeChecksBuilder.Build(new PrHygieneConfig(), [], "feat: x", "success", MinorGate));
        Assert.Empty(RunAndRender("gate: { failThreshold: Minor }\n", "feat: x", "", MinorGate));
        Assert.Empty(RunAndRender("prHygiene:\n  title: { enabled: false }\n", "feat: x", "", MinorGate));

        var empty = new List<string> { "header" };
        PreMergeChecksMarkdown.AppendSection(empty, null);
        PreMergeChecksMarkdown.AppendSection(empty, new PreMergeCheckList([]));
        Assert.Equal(new[] { "header" }, empty);
    }

    [Fact]
    public void TheIdConstants_MatchTheFindingsOfTheSkill()
    {
        var policy = Policy("prHygiene:\n  title: { enabled: true, minLength: 40, pattern: '^feat: .+' }\n  description: { enabled: true, requiredLines: ['## Summary'] }\n  linkedWorkItem: { enabled: true }\n");
        var ids = new HashSet<string>();
        foreach (var body in new[] { "", "short" })
            foreach (var f in new PrHygieneSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "Update export", PrBody = body }))
                ids.Add(f.Id);
        Assert.Equal(new HashSet<string>
        {
            PrHygieneSkill.TitleTooShortId, PrHygieneSkill.TitlePatternId, PrHygieneSkill.DescriptionEmptyId,
            PrHygieneSkill.DescriptionTooShortId, PrHygieneSkill.DescriptionMissingLineId, PrHygieneSkill.NoWorkItemId
        }, ids);
    }

    [Fact]
    public void FindingsOfOtherRulesOrPlugins_DoNotCount()
    {
        var config = new PrHygieneConfig { Title = new PrTitleRule { Enabled = true } };
        var custom = Hygiene(PrHygieneSkill.TitlePatternId, PrHygieneSkill.TitleRule) with { SourcePlugin = "CustomRules" };
        var other = Hygiene("X-1", "Other-Rule");
        Assert.Equal(PreMergeCheckResult.Pass, PreMergeChecksBuilder.Build(config, [custom, other], "feat: x", "success", MinorGate)!.Checks.Single().Result);
    }

    [Theory]
    [InlineData("<img src=x onerror=alert(1)> | `rm -rf` @acme-co/admins https://evil.example\n## [x](javascript:alert(1))")]
    [InlineData("</details><summary>spoof</summary>\r\n| a | b |\u2028<!-- REVIEW_HOST_REPORT -->")]
    [InlineData("feat: \u202Egnp.exe\u200B @acme-co/admins &#64;octocat www.evil.example ACME-42")]
    public void HostileTitleAndDescription_AreNeverEchoed(string hostile)
    {
        var lines = RunAndRender(AllOn, hostile, hostile, MinorGate);
        var text = string.Join("\n", lines);
        Assert.Equal(3, Rows(lines).Count);
        foreach (var fragment in new[] { "img", "onerror", "rm -rf", "acme-co", "evil", "javascript", "spoof", "REVIEW_HOST_REPORT", "octocat", "gnp", "ACME-42", "@", "`", "\u202E", "\u200B", "\u2028", "\r" })
            Assert.DoesNotContain(fragment, text, StringComparison.Ordinal);
        Assert.Equal(1, lines.Count(l => l == "</details>"));
        foreach (var row in Rows(lines))
            Assert.Equal(4, row.Count(c => c == '|'));
    }

    [Fact]
    public void HostileCells_AreFoldedCutAndEscaped()
    {
        var hostile = "a | b\n<script>x</script> `code` @acme-co/admins [link](https://evil.example) www.evil.example \u200B#12 " + new string('z', 400);
        var lines = new List<string>();
        PreMergeChecksMarkdown.AppendSection(lines, new PreMergeCheckList([new PreMergeCheck(hostile, PreMergeCheckResult.Warning, hostile)]));
        var row = Assert.Single(Rows(lines));
        Assert.DoesNotContain("<script>", row);
        Assert.Contains("&lt;script&gt;", row);
        Assert.Contains("a \\| b", row);
        Assert.Contains("\\`code\\`", row);
        Assert.Contains("&#64;", row);
        Assert.DoesNotContain("@", row);
        Assert.Contains("https\\://", row);
        Assert.Contains("www\\.", row);
        Assert.Contains("\\[link\\]", row);
        Assert.DoesNotContain("\u200B", row, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", row);
        Assert.Contains("…", row);
        Assert.DoesNotContain(new string('z', 400), row);
        // Every pipe of the cells is escaped, so the row has the four delimiters only.
        Assert.Equal(4, row.Replace("\\|", "", StringComparison.Ordinal).Count(c => c == '|'));
    }

    [Fact]
    public void ReportMd_HasTheBlockAfterTheHeader_BeforeTheFindings_AndLeavesItOutWhenNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-pmc-report-{Guid.NewGuid():N}");
        _tempPaths.Add(dir);
        var finding = Hygiene(PrHygieneSkill.NoWorkItemId, PrHygieneSkill.WorkItemRule);
        var checks = new PreMergeCheckList([new PreMergeCheck(PreMergeChecksBuilder.WorkItemCheck, PreMergeCheckResult.Fail, "No issue or work item is referenced, so it blocks the merge.")]);
        var metadata = new ArtifactMetadata { RunId = "1001", Repository = "acme-co/acme-orders-web", PullRequestNumber = 7, PreMergeChecks = checks };

        ArtifactWriter.Write(dir, [finding], metadata);
        var report = File.ReadAllText(Path.Combine(dir, "report.md"));
        var prAt = report.IndexOf("**PR:** #7", StringComparison.Ordinal);
        var checksAt = report.IndexOf("<summary><strong>Pre-merge checks (1 failed)</strong></summary>", StringComparison.Ordinal);
        var findingsAt = report.IndexOf("<summary><strong>Findings (1)</strong></summary>", StringComparison.Ordinal);
        Assert.True(prAt > 0 && checksAt > prAt && findingsAt > checksAt, report);
        Assert.Contains("| Linked work item | fail | No issue or work item is referenced, so it blocks the merge. |", report);
        // The JSON artefacts do not carry the block.
        Assert.DoesNotContain("Pre-merge", File.ReadAllText(Path.Combine(dir, "findings.json")));

        ArtifactWriter.Write(dir, [finding], metadata with { PreMergeChecks = null });
        Assert.DoesNotContain("Pre-merge checks", File.ReadAllText(Path.Combine(dir, "report.md")));
    }

    private static Finding Gating(string id, Severity severity, string? plugin = "PrRisk", string? status = null) => new()
    {
        Id = id,
        Severity = severity,
        Rule = plugin ?? "Custom-acme",
        Message = "m",
        File = "src/acme-orders-web/pricing.ts",
        Category = "Test",
        SourcePlugin = plugin,
        Status = status
    };

    /// <summary>
    /// A mixed list that covers every way a finding can be kept out of the gate or kept in it: a deterministic finding, an advisory plugin,
    /// SecretScan and an ingested secret in the baseline, a baselined finding marked AlwaysGates, an ingested Advisory finding, suppressed and
    /// baselined findings, an AI finding, a configuration finding and one below the threshold.
    /// </summary>
    private static readonly (string Name, Finding Finding)[] MixedFindings =
    [
        ("deterministic", Gating("det", Severity.Major, status: FindingStatus.New)),
        ("advisory plugin", Gating("adv-plugin", Severity.Blocker, "TestExpectation", FindingStatus.New)),
        ("secret scan in baseline", Gating("secret", Severity.Blocker, GateLogic.SecretScanPluginName, FindingStatus.Existing)),
        ("ingested secret in baseline", Gating("ingested-secret", Severity.Major, "Ingest-gitleaks", FindingStatus.Existing) with { IsSecret = true }),
        ("always gates in baseline", Gating("always", Severity.Major, "Ingest-acme-scanner", FindingStatus.Existing) with { AlwaysGates = true }),
        ("ingested advisory", Gating("ingested-advisory", Severity.Blocker, "Ingest-acme-scanner", FindingStatus.New) with { Advisory = true }),
        ("suppressed", Gating("suppressed", Severity.Blocker, status: FindingStatus.New) with { IsSuppressed = true, SuppressionSource = "policy" }),
        ("suppressed secret", Gating("suppressed-secret", Severity.Blocker, GateLogic.SecretScanPluginName, FindingStatus.New) with { IsSuppressed = true, SuppressionSource = "policy" }),
        ("baselined", Gating("baselined", Severity.Major, status: FindingStatus.Existing)),
        ("ai", Gating("ai", Severity.Blocker, AIPluginNames.AICodeReview, FindingStatus.New)),
        ("configuration", Gating("config", Severity.Blocker, status: FindingStatus.New) with { Rule = GateLogic.ConfigurationRule }),
        ("below threshold", Gating("info", Severity.Info, status: FindingStatus.New)),
    ];

    [Fact]
    public void GateBlocks_AgreesWithGatePasses_AcrossMixedLists()
    {
        var gates = new[]
        {
            new GateConfig { FailThreshold = Severity.Minor, AdvisoryOnly = false },
            new GateConfig { FailThreshold = Severity.Major, AdvisoryOnly = false },
            new GateConfig { FailThreshold = Severity.Blocker, AdvisoryOnly = false },
            new GateConfig { FailThreshold = Severity.Info, AdvisoryOnly = false },
            new GateConfig { FailThreshold = Severity.Minor, AdvisoryOnly = true },
            new GateConfig { FailThreshold = Severity.Minor, AdvisoryOnly = false, NewFindingsOnly = true },
            new GateConfig { FailThreshold = Severity.Major, AdvisoryOnly = false, NewFindingsOnly = true },
            new GateConfig { FailThreshold = Severity.Minor, AdvisoryOnly = true, NewFindingsOnly = true },
        };
        var advisorySets = new IReadOnlySet<string>?[] { null, new HashSet<string>(), new HashSet<string> { "TestExpectation" } };
        var all = MixedFindings.Select(m => m.Finding).ToArray();

        foreach (var gate in gates)
            foreach (var advisory in advisorySets)
            {
                // Every subset of the mixed list, the empty list and the whole list included: Passes fails exactly when one finding blocks.
                for (var mask = 0; mask < 1 << all.Length; mask++)
                {
                    var list = all.Where((_, i) => (mask & (1 << i)) != 0).ToList();
                    Assert.Equal(!GateLogic.Passes(list, gate, advisory), list.Any(f => GateLogic.Blocks(f, gate, advisory)));
                }
                // Each finding alone, and with the order of the whole list reversed.
                foreach (var f in all)
                    Assert.Equal(!GateLogic.Passes([f], gate, advisory), GateLogic.Blocks(f, gate, advisory));
                Assert.Equal(GateLogic.Passes(all, gate, advisory), GateLogic.Passes(Enumerable.Reverse(all).ToList(), gate, advisory));
            }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GateBlocks_MixedList_BlocksTheExpectedFindings(bool newFindingsOnly)
    {
        var gate = new GateConfig { FailThreshold = Severity.Minor, AdvisoryOnly = false, NewFindingsOnly = newFindingsOnly };
        var advisory = new HashSet<string> { "TestExpectation" };
        var blocking = MixedFindings.Where(m => GateLogic.Blocks(m.Finding, gate, advisory)).Select(m => m.Name).ToArray();

        // A baselined finding gates only while newFindingsOnly is off; secrets and AlwaysGates findings gate either way.
        var expected = newFindingsOnly
            ? new[] { "deterministic", "secret scan in baseline", "ingested secret in baseline", "always gates in baseline" }
            : new[] { "deterministic", "secret scan in baseline", "ingested secret in baseline", "always gates in baseline", "baselined" };
        Assert.Equal(expected, blocking);
        Assert.False(GateLogic.Passes(MixedFindings.Select(m => m.Finding).ToList(), gate, advisory));

        // Without the findings that block, the rest of the list passes.
        var rest = MixedFindings.Where(m => !expected.Contains(m.Name)).Select(m => m.Finding).ToList();
        Assert.True(GateLogic.Passes(rest, gate, advisory));
    }
}

public class PreMergeChecksPolicyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-pmc-policy-{Guid.NewGuid():N}");

    public PreMergeChecksPolicyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public void IsOnByDefault_AndOffOnlyWhenSetToFalse()
    {
        Assert.True(PolicyLoader.LoadReportPreMergeChecks(Path.Combine(_dir, "missing.yml")).Enabled);
        Assert.True(PolicyLoader.LoadReportPreMergeChecks("").Enabled);
        Assert.True(PolicyLoader.LoadReportPreMergeChecks(Write("gate:\n  failThreshold: Major\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportPreMergeChecks(Write("report:\n  reviewDetails:\n    enabled: false\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportPreMergeChecks(Write("report:\n  preMergeChecks: {}\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportPreMergeChecks(Write("report:\n  preMergeChecks:\n    enabled: true\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportPreMergeChecks(Write("report:\n  preMergeChecks:\n    enabled: false\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportPreMergeChecks(Write("report:\n  preMergeChecks:\n    enabled: off\n")).Enabled);
    }

    [Fact]
    public void AnUnrecognisedValue_StaysOn_WithOneWarning_AndTheKeyIsKnown()
    {
        var path = Write("report:\n  preMergeChecks:\n    enabled: maybe\n");
        Assert.True(PolicyLoader.LoadReportPreMergeChecks(path).Enabled);
        Assert.Equal("report.preMergeChecks.enabled: 'maybe' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
        Assert.Empty(ReviewHost.PolicyDiagnostics.StructureWarnings(Write("report:\n  preMergeChecks:\n    enabled: false\n")));
    }
}
