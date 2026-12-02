using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class PrHygieneSkillTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    private string Policy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-prh-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    private static IReadOnlyList<Finding> Run(string policy, string? title, string? body, ReviewContext? context = null) =>
        new PrHygieneSkill().Evaluate((context ?? new ReviewContext { RepoRoot = "/tmp" }) with { PolicyPath = policy, PrTitle = title, PrBody = body });

    private static string[] Ids(IReadOnlyList<Finding> findings) => findings.Select(f => f.Id).ToArray();

    private const string AllOn = """
        prHygiene:
          title: { enabled: true, minLength: 12, pattern: '^(feat|fix|docs|chore)(\([a-z0-9-]+\))?: .+' }
          description: { enabled: true, minLength: 30, requiredLines: ['## Summary', '- [ ] Tests added', '- [x] No secrets in the diff'] }
          linkedWorkItem: { enabled: true, patterns: ['ACME-[0-9]+'] }
        """;

    private const string GoodBody = """
        ## Summary
        Adds the order export for the acme-orders-web back office.

        - [x] Tests added
        - [x] No secrets in the diff

        Closes #42
        """;

    // --- Off by default ---

    [Fact]
    public void NoPrHygieneSection_ReturnsNoFindings()
    {
        var policy = Policy("gate: { failThreshold: Info }\n");
        Assert.Empty(Run(policy, "x", ""));
    }

    [Fact]
    public void SectionWithEveryRuleOff_ReturnsNoFindings()
    {
        var policy = Policy("""
            prHygiene:
              title: { minLength: 50, pattern: '^never$' }
              description: { enabled: false, requiredLines: ['## Summary'] }
              linkedWorkItem: { enabled: false }
            """);
        Assert.Empty(Run(policy, "x", ""));
    }

    [Fact]
    public void NoPolicyPath_ReturnsNoFindings()
    {
        var findings = new PrHygieneSkill().Evaluate(new ReviewContext { RepoRoot = "/tmp", PrTitle = "x", PrBody = "" });
        Assert.Empty(findings);
    }

    [Fact]
    public void NoPrTitle_SkipsTheRules_AndRecordsALimit()
    {
        var context = new ReviewContext { RepoRoot = "/tmp" };
        var findings = Run(Policy(AllOn), null, null, context);

        Assert.Empty(findings);
        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("PrHygiene", limit.Area);
        Assert.Equal(AnalysisLimitKinds.Skip, limit.Kind);
    }

    [Fact]
    public void AllRulesOn_AWellFormedPullRequest_Passes()
    {
        Assert.Empty(Run(Policy(AllOn), "feat(orders): add the order export", GoodBody));
    }

    // --- Title ---

    [Fact]
    public void Title_ShorterThanMinLength_IsAFinding()
    {
        var policy = Policy("prHygiene:\n  title: { enabled: true, minLength: 12 }\n");
        var finding = Assert.Single(Run(policy, "  fix: typo  ", ""));

        Assert.Equal("PrHygiene-TitleTooShort", finding.Id);
        Assert.Equal(PrHygieneSkill.TitleRule, finding.Rule);
        Assert.Equal(Severity.Minor, finding.Severity);
        Assert.Equal("", finding.File);
        Assert.Contains("9 characters", finding.Message);
        Assert.Contains("at least 12", finding.Message);
    }

    [Fact]
    public void Title_DefaultMinLengthIsTen()
    {
        var policy = Policy("prHygiene:\n  title: { enabled: true }\n");
        Assert.Equal(["PrHygiene-TitleTooShort"], Ids(Run(policy, "fix: typo", "")));
        Assert.Empty(Run(policy, "fix: typos", ""));
    }

    [Fact]
    public void Title_NotMatchingThePattern_IsAFinding_AndMatchingPasses()
    {
        var policy = Policy("prHygiene:\n  title: { enabled: true, minLength: 0, pattern: '^(feat|fix): .+', severity: major }\n");

        var finding = Assert.Single(Run(policy, "Update the order export", ""));
        Assert.Equal("PrHygiene-TitlePattern", finding.Id);
        Assert.Equal(Severity.Major, finding.Severity);
        Assert.DoesNotContain("Update the order export", finding.Message);
        Assert.Empty(Run(policy, "feat: update the order export", ""));
    }

    [Fact]
    public void Title_AnInvalidPattern_IsAConfigNote_AndTheLengthStillRuns()
    {
        var policy = Policy("prHygiene:\n  title: { enabled: true, minLength: 20, pattern: '([a-z' }\n");
        var findings = Run(policy, "short title", "");

        Assert.Contains(findings, f => f.Rule == GateLogic.ConfigurationRule && f.Message.Contains("prHygiene.title.pattern"));
        Assert.Contains(findings, f => f.Id == "PrHygiene-TitleTooShort");
        Assert.DoesNotContain(findings, f => f.Id == "PrHygiene-TitlePattern");
    }

    // --- Description ---

    [Fact]
    public void Description_Empty_IsAFinding()
    {
        var policy = Policy("prHygiene:\n  description: { enabled: true }\n");
        var finding = Assert.Single(Run(policy, "feat: add the order export", "   \n"));
        Assert.Equal("PrHygiene-DescriptionEmpty", finding.Id);
        Assert.Equal(PrHygieneSkill.DescriptionRule, finding.Rule);
    }

    [Fact]
    public void Description_NullBody_IsEmpty()
    {
        var policy = Policy("prHygiene:\n  description: { enabled: true, minLength: 0 }\n");
        Assert.Equal(["PrHygiene-DescriptionEmpty"], Ids(Run(policy, "feat: add the order export", null)));
    }

    [Fact]
    public void Description_OnlyTemplateComments_IsEmpty()
    {
        var policy = Policy("prHygiene:\n  description: { enabled: true }\n");
        var body = "<!-- Describe the change. -->\n<!-- Link the work item: Closes #123 -->\n";
        Assert.Equal(["PrHygiene-DescriptionEmpty"], Ids(Run(policy, "feat: add the order export", body)));
    }

    [Fact]
    public void Description_ShorterThanMinLength_IsAFinding_AndLongEnoughPasses()
    {
        var policy = Policy("prHygiene:\n  description: { enabled: true, minLength: 30 }\n");

        var finding = Assert.Single(Run(policy, "feat: add the order export", "Adds the export."));
        Assert.Equal("PrHygiene-DescriptionTooShort", finding.Id);
        Assert.Contains("16 characters", finding.Message);
        Assert.Empty(Run(policy, "feat: add the order export", "Adds the order export to the back office."));
    }

    [Fact]
    public void Description_MissingRequiredLines_GiveOneFindingEach()
    {
        var policy = Policy("prHygiene:\n  description: { enabled: true, minLength: 0, requiredLines: ['## Summary', '## Testing', '- [ ] Tests added'] }\n");
        var findings = Run(policy, "feat: add the order export", "## summary\nAdds the export.\n");

        Assert.Equal(2, findings.Count);
        Assert.All(findings, f => Assert.Equal("PrHygiene-DescriptionMissingLine", f.Id));
        Assert.Contains(findings, f => f.Message.Contains("'## Testing'"));
        Assert.Contains(findings, f => f.Message.Contains("'- [ ] Tests added'"));
    }

    [Fact]
    public void Description_ARequiredLineInsideAComment_DoesNotCount()
    {
        var policy = Policy("prHygiene:\n  description: { enabled: true, minLength: 0, requiredLines: ['## Testing'] }\n");
        var findings = Run(policy, "feat: add the order export", "Adds the export.\n<!--\n## Testing\n-->\n");
        Assert.Equal(["PrHygiene-DescriptionMissingLine"], Ids(findings));
    }

    [Theory]
    [InlineData("- [ ] Tests added", "- [ ] Tests added", true)]
    [InlineData("- [ ] Tests added", "* [x] tests added", true)]
    [InlineData("- [x] Tests added", "- [X] Tests added", true)]
    [InlineData("- [x] Tests added", "- [ ] Tests added", false)]
    [InlineData("- [ ] Tests added", "Tests added", false)]
    [InlineData("## Summary", "## SUMMARY", true)]
    [InlineData("## Summary", "### Summary", false)]
    public void LineMatches_HeadingsAndCheckboxes(string required, string line, bool expected)
    {
        Assert.Equal(expected, PrHygieneSkill.LineMatches(required, line));
    }

    // --- Linked work item ---

    [Theory]
    [InlineData("feat: add the order export", "Closes #42")]
    [InlineData("feat: add the order export (#42)", "")]
    [InlineData("feat: add the order export", "Part of acme-co/acme-orders-web#42")]
    [InlineData("feat: add the order export", "AB#1234")]
    [InlineData("feat: add the order export", "Fixes https://github.com/acme-co/acme-orders-web/issues/42")]
    [InlineData("feat: ACME-77 add the order export", "")]
    public void LinkedWorkItem_AReference_Passes(string title, string body)
    {
        var policy = Policy("prHygiene:\n  linkedWorkItem: { enabled: true, patterns: ['ACME-[0-9]+'] }\n");
        Assert.Empty(Run(policy, title, body));
    }

    [Fact]
    public void LinkedWorkItem_NoReference_IsAFinding()
    {
        var policy = Policy("prHygiene:\n  linkedWorkItem: { enabled: true, severity: Blocker }\n");
        var finding = Assert.Single(Run(policy, "feat: add the order export", "Adds the export. See ACME-77."));

        Assert.Equal("PrHygiene-NoWorkItem", finding.Id);
        Assert.Equal(PrHygieneSkill.WorkItemRule, finding.Rule);
        Assert.Equal(Severity.Blocker, finding.Severity);
    }

    [Fact]
    public void LinkedWorkItem_AReferenceOnlyInATemplateComment_DoesNotCount()
    {
        var policy = Policy("prHygiene:\n  linkedWorkItem: { enabled: true }\n");
        Assert.Equal(["PrHygiene-NoWorkItem"], Ids(Run(policy, "feat: add the order export", "Adds it.\n<!-- Closes #123 -->")));
    }

    // --- Pipeline ---

    [Fact]
    public void Findings_GateByTheirSeverity_LikeOtherDeterministicFindings()
    {
        var policy = Policy("""
            gate: { failThreshold: Major, advisoryOnly: false }
            prHygiene:
              linkedWorkItem: { enabled: true, severity: Major }
            """);
        var findings = new PrHygienePlugin().Run(new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "feat: add the order export", PrBody = "Adds it." })
            .Select(f => f with { SourcePlugin = "PrHygiene" }).ToList();

        Assert.False(GateLogic.Passes(findings, PolicyLoader.LoadGate(policy), PolicyLoader.LoadAdvisoryOnlyPluginNames(policy)));
    }

    [Fact]
    public void Findings_AreWrittenToFindingsJson()
    {
        var policy = Policy("prHygiene:\n  description: { enabled: true }\n");
        var findings = Run(policy, "feat: add the order export", "");
        var output = Path.Combine(Path.GetTempPath(), $"eip-prh-out-{Guid.NewGuid():N}");
        Directory.CreateDirectory(output);
        try
        {
            ArtifactWriter.Write(output, findings);
            var json = File.ReadAllText(Path.Combine(output, "findings.json"));
            Assert.Contains("PrHygiene-DescriptionEmpty", json);
            Assert.Contains("The pull request description is empty.", File.ReadAllText(Path.Combine(output, "report.md")));
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    [Fact]
    public void StripHtmlComments_RemovesClosedAndUnclosedComments()
    {
        Assert.Equal("a  b", PrHygieneSkill.StripHtmlComments("a <!-- x --> b"));
        Assert.Equal("a ", PrHygieneSkill.StripHtmlComments("a <!-- never closed"));
    }
}
