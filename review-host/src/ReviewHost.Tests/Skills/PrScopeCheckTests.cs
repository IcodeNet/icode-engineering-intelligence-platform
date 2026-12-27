using System.Diagnostics;
using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The deterministic out-of-scope check (<c>prHygiene.scope</c>): the policy keys, reading the declared areas from the description's Scope section and from the
/// "Affected areas" field of a linked issue, matching the changed paths with the globs of <c>templates.areas</c> and <c>alwaysInScope</c>, the three findings,
/// the caps, the Pre-merge checks row, and the hostile text that a pull request or an issue can carry.
/// </summary>
public class PrScopeCheckTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch (IOException) { }
        }
    }

    private string Policy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-scope-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    private const string Areas = "templates:\n  areas:\n    web: ['src/web/**']\n    api: ['src/api/**', 'src/shared/*.ts']\n    docs: ['docs/**']\n";
    private const string Warning = "prHygiene:\n  scope:\n    mode: warning\n";
    private static readonly GateConfig MinorGate = new() { FailThreshold = Severity.Minor, AdvisoryOnly = false };

    private static LinkedIssueLookup Issue(string reference, string? affectedAreas, bool pullRequest = false) => new()
    {
        References = [new LinkedIssueCheck(reference, true, LinkedIssueStatus.Read, new LinkedIssueFacts(true, null, pullRequest, [], affectedAreas))]
    };

    private (List<Finding> Findings, IReadOnlyList<AnalysisLimit> Limits) Run(
        string yaml, string body, string[] files, LinkedIssueLookup? issues = null, string[]? pullRequestPaths = null, string? title = "feat: export the orders")
    {
        var limits = new AnalysisLimits();
        var context = new ReviewContext
        {
            RepoRoot = "/tmp", PolicyPath = Policy(yaml), PrTitle = title, PrBody = body, ChangedFiles = files, PullRequestPaths = pullRequestPaths,
            LinkedIssues = issues, Limits = limits
        };
        var findings = new PrHygieneSkill().Evaluate(context).Select(f => f with { SourcePlugin = PrHygieneSkill.PluginName }).ToList();
        return (findings, limits.Snapshot());
    }

    private static string[] Ids(IEnumerable<Finding> findings) => findings.Select(f => f.Id).ToArray();

    private PrScopeDeclaration Declare(string yaml, string body, LinkedIssueLookup? issues = null)
    {
        var path = Policy(yaml);
        return PrScopeCheck.Declare(PolicyLoader.LoadPrHygiene(path).Scope, PolicyLoader.LoadTemplates(path), PrHygieneSkill.NormaliseBody(body), issues);
    }

    // --- Policy keys ---

    [Fact]
    public void Loader_ReadsEveryKey_WithTheDefaults()
    {
        Assert.False(PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  scope:\n    heading: Areas\n")).Scope.Enabled);

        var config = PolicyLoader.LoadPrHygiene(Policy(Warning));
        var scope = config.Scope;
        Assert.True(scope.Enabled);
        Assert.Equal(PrCheckMode.Warning, scope.Mode);
        Assert.Equal("Scope", scope.Heading);
        Assert.True(scope.UseDescription);
        Assert.True(scope.UseLinkedIssue);
        Assert.Equal(new[] { "**/*.md", "**/packages.lock.json", "**/package-lock.json" }, scope.AlwaysInScope);
        Assert.False(scope.RequireDeclared);
        Assert.Equal(10, scope.MaxFiles);
        Assert.Equal(Severity.Minor, scope.Severity);
        Assert.True(config.AnyEnabled);
        Assert.Empty(config.Warnings);

        var full = PolicyLoader.LoadPrHygiene(Policy(
            "prHygiene:\n  scope:\n    mode: error\n    heading: Affected areas\n    sources: [linkedIssue]\n    alwaysInScope: ['**/*.txt']\n    requireDeclared: true\n    maxFiles: 3\n    severity: major\n"));
        Assert.Equal(PrCheckMode.Error, full.Scope.Mode);
        Assert.Equal("Affected areas", full.Scope.Heading);
        Assert.False(full.Scope.UseDescription);
        Assert.True(full.Scope.UseLinkedIssue);
        Assert.Equal(new[] { "**/*.txt" }, full.Scope.AlwaysInScope);
        Assert.True(full.Scope.RequireDeclared);
        Assert.Equal(3, full.Scope.MaxFiles);
        Assert.Equal(Severity.Major, full.Scope.Severity);
        Assert.Equal(new[] { "prHygiene.scope" }, full.ErrorModeRuleKeys);
        Assert.Empty(full.Warnings);
    }

    [Fact]
    public void AnEmptyAlwaysInScope_MeansNoFileIsAlwaysInScope_AndTheLegacyEnabledKeyTurnsTheRuleOn()
    {
        var empty = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  scope:\n    mode: warning\n    alwaysInScope: []\n"));
        Assert.Empty(empty.Scope.AlwaysInScope);
        var legacy = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  scope:\n    enabled: true\n"));
        Assert.True(legacy.Scope.Enabled);
        Assert.Equal(PrCheckMode.BySeverity, legacy.Scope.Mode);
    }

    [Fact]
    public void Loader_ReportsValuesItCannotUse_AndKeepsTheDefaults()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy(
            $"prHygiene:\n  scope:\n    mode: warning\n    heading: '{new string('h', 81)}'\n    sources: [commits, '']\n    maxFiles: 0\n    requireDeclared: maybe\n    severity: urgent\n"));
        Assert.Equal("Scope", config.Scope.Heading);
        Assert.True(config.Scope.UseDescription && config.Scope.UseLinkedIssue);
        Assert.Equal(10, config.Scope.MaxFiles);
        Assert.False(config.Scope.RequireDeclared);
        Assert.Equal(Severity.Minor, config.Scope.Severity);
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.scope.heading: not a heading of 1 to 80 characters", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.scope.sources: 'commits' is not description or linkedIssue", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.scope.sources: no usable source", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.scope.maxFiles: '0' is not a whole number from 1 to 100", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.scope.severity: 'urgent'", StringComparison.Ordinal));
        Assert.Contains(PolicyLoader.GetBooleanWarnings(Policy("prHygiene:\n  scope:\n    mode: warning\n    requireDeclared: maybe\n")),
            w => w.StartsWith("prHygiene.scope.requireDeclared: 'maybe' is not a boolean", StringComparison.Ordinal));
    }

    [Fact]
    public void TooManyAlwaysInScopeGlobs_AreCappedAndReported()
    {
        var globs = string.Join(", ", Enumerable.Range(0, 101).Select(i => $"'docs/{i}/**'"));
        var config = PolicyLoader.LoadPrHygiene(Policy($"prHygiene:\n  scope:\n    mode: warning\n    alwaysInScope: [{globs}]\n"));
        Assert.Equal(100, config.Scope.AlwaysInScope.Count);
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.scope.alwaysInScope: more than 100 globs", StringComparison.Ordinal));
    }

    // --- Reading the declared areas from the description ---

    [Theory]
    [InlineData("## Scope\n- web\n- api\n", "web,api")]
    [InlineData("## Scope\n* web\n+ api\n", "web,api")]
    [InlineData("## Scope\nweb, api\n", "web,api")]
    [InlineData("## Scope\nweb,api,docs\n", "web,api,docs")]
    [InlineData("## Scope\n- web, api\n- docs\n", "web,api,docs")]
    [InlineData("## scope\nWEB\nApI\n", "web,api")]
    [InlineData("## Scope ##\nweb\n", "web")]
    [InlineData("## Scope\n`web`, `api`\n", "web,api")]
    [InlineData("## Scope\r\nweb\r\napi\r\n", "web,api")]
    [InlineData("## Scope\n\n  web  \n\n  api\n\n", "web,api")]
    [InlineData("## Scope\nweb\nweb\nWeb\n", "web")]
    [InlineData("## Scope\n<!-- Name the affected areas -->\nweb\n", "web")]
    [InlineData("## Summary\nText\n\n## Scope\nweb\n\n## Testing\napi\n", "web")]
    [InlineData("## Scope\nweb\n### Notes\napi\n", "web,api")]
    [InlineData("## Sco​pe\nw​eb\n", "web")]
    public void TheScopeSection_IsReadByLineAndByComma(string body, string expectedKnown)
    {
        var declaration = Declare(Warning + Areas, body);
        Assert.Equal(PrScopeState.Declared, declaration.State);
        Assert.Equal(expectedKnown.Split(','), declaration.KnownAreas.Select(a => a.Name).OrderBy(n => Array.IndexOf(new[] { "web", "api", "docs" }, n)).ToArray());
        Assert.Empty(declaration.UnknownNames);
    }

    [Theory]
    [InlineData("")]
    [InlineData("## Summary\nweb\n")]
    [InlineData("### Scope\nweb\n")]
    [InlineData("# Scope\nweb\n")]
    [InlineData("```\n## Scope\nweb\n```\n")]
    [InlineData("## Scope\n\n## Testing\nweb\n")]
    [InlineData("## Scope\n_No response_\n")]
    [InlineData("<!-- ## Scope\nweb -->\n")]
    [InlineData("Scope: web\n")]
    public void NoScopeSection_OrAnEmptyOne_DeclaresNothing(string body)
    {
        var declaration = Declare(Warning + Areas, body);
        Assert.Equal(PrScopeState.NoneDeclared, declaration.State);
        Assert.Empty(declaration.KnownAreas);
        Assert.Empty(declaration.UnknownNames);
    }

    [Fact]
    public void TheHeading_FollowsThePolicy_AndAMatchNeverGoesBeyondTheNames()
    {
        var yaml = "prHygiene:\n  scope:\n    mode: warning\n    heading: Affected areas\n" + Areas;
        Assert.Equal(PrScopeState.Declared, Declare(yaml, "## Affected   Areas\nweb\n").State);
        Assert.Equal(PrScopeState.NoneDeclared, Declare(yaml, "## Scope\nweb\n").State);

        // A prefix, a substring, another case of the same letters in a longer word, or a path is no area: it is unknown.
        var declaration = Declare(Warning + Areas, "## Scope\nwe\nwebsite\nweb-ui\nsrc/web\napis\n");
        Assert.Empty(declaration.KnownAreas);
        Assert.Equal(new[] { "we", "website", "web-ui", "src/web", "apis" }, declaration.UnknownNames);
    }

    [Fact]
    public void TheDescription_IsNotRead_WhenTheSourcesLeaveItOut()
    {
        var yaml = "prHygiene:\n  scope:\n    mode: warning\n    sources: [linkedIssue]\n" + Areas;
        Assert.Equal(PrScopeState.NoneDeclared, Declare(yaml, "## Scope\nweb\n").State);
    }

    // --- Reading the declared areas from a linked issue ---

    [Theory]
    [InlineData("### What needs doing\n\nExport\n\n### Affected areas\n\nweb, api\n", "web, api")]
    [InlineData("### Affected areas\n\n- web\n- api\n", "- web\n- api")]
    [InlineData("### AFFECTED   AREAS\nweb\n### Next field\napi\n", "web")]
    [InlineData("### Affected areas\n\nweb\n\n## Another heading\napi\n", "web")]
    [InlineData("### Affected areas\n\n_No response_\n", "")]
    [InlineData("intro\n### Affected areas ###\nweb\n", "web")]
    [InlineData("### Affected areas\n<!-- a comment -->\nweb\n", "web")]
    [InlineData("### Affected areas\r\nweb\r\n", "web")]
    [InlineData("### Affec​ted areas\nw​eb\n", "web")]
    [InlineData("### Affected areas\nweb\n#### A deeper heading\napi\n", "web\n#### A deeper heading\napi")]
    public void TheAffectedAreasSection_OfAnIssueBody_IsExtracted(string issueBody, string expected)
    {
        Assert.Equal(expected, ScopeAreaNames.ExtractIssueSection(issueBody));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("No headings at all, web and api")]
    [InlineData("## Affected areas\nweb\n")]
    [InlineData("#### Affected areas\nweb\n")]
    [InlineData("```\n### Affected areas\nweb\n```\n")]
    [InlineData("<!-- ### Affected areas\nweb -->")]
    [InlineData("### Affected areas of the system\nweb\n")]
    public void AnIssueBodyWithoutTheHeading_HasNoAffectedAreas(string? issueBody)
    {
        Assert.Null(ScopeAreaNames.ExtractIssueSection(issueBody));
    }

    [Fact]
    public void TheAffectedAreasText_IsCutToItsCaps()
    {
        var manyLines = "### Affected areas\n" + string.Join("\n", Enumerable.Range(0, 80).Select(i => $"area-{i}"));
        Assert.Equal(PrHygieneLimits.MaxIssueAreasLines, ScopeAreaNames.ExtractIssueSection(manyLines)!.Split('\n').Length);

        var longLines = "### Affected areas\n" + string.Join("\n", Enumerable.Range(0, 20).Select(_ => new string('a', 400)));
        Assert.True(ScopeAreaNames.ExtractIssueSection(longLines)!.Length <= PrHygieneLimits.MaxIssueAreasChars);

        var huge = "x\n" + new string('y', 3_000_000) + "\n### Affected areas\nweb\n";
        var clock = Stopwatch.StartNew();
        Assert.Equal("web", ScopeAreaNames.ExtractIssueSection(huge));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "a large issue body is read in linear time");
    }

    [Fact]
    public void TheProvider_KeepsOnlyTheAffectedAreasOfTheBody()
    {
        var json = "{\"state\": \"open\", \"state_reason\": null, \"title\": \"Synthetic title\", \"labels\": [], " +
                   "\"body\": \"### What needs doing and why\\n\\nSynthetic secret-looking text\\n\\n### Affected areas\\n\\napi, payments\\n\"}";
        var facts = GitHubIssueProvider.ParseIssue(Encoding.UTF8.GetBytes(json));
        Assert.NotNull(facts);
        Assert.Equal("api, payments", facts!.AffectedAreas);
        Assert.DoesNotContain("Synthetic", facts.ToString(), StringComparison.Ordinal);

        Assert.Null(GitHubIssueProvider.ParseIssue(Encoding.UTF8.GetBytes("{\"state\": \"open\", \"body\": \"Closes nothing\"}"))!.AffectedAreas);
        Assert.Null(GitHubIssueProvider.ParseIssue(Encoding.UTF8.GetBytes("{\"state\": \"open\", \"body\": null}"))!.AffectedAreas);
        Assert.Null(GitHubIssueProvider.ParseIssue(Encoding.UTF8.GetBytes("{\"state\": \"open\"}"))!.AffectedAreas);
    }

    [Fact]
    public void TheAreasOfALinkedIssue_AreAddedToTheDescriptionsAreas()
    {
        var declaration = Declare(Warning + Areas, "## Scope\nweb\n", Issue("#12", "api, payments"));
        Assert.Equal(new[] { "web", "api" }, declaration.KnownAreas.Select(a => a.Name).OrderBy(n => n == "web" ? 0 : 1).ToArray());
        Assert.Equal(new[] { "payments" }, declaration.UnknownNames);
    }

    [Fact]
    public void ALinkedIssue_IsIgnored_WhenItIsAPullRequest_WasNotRead_OrTheSourcesLeaveItOut()
    {
        Assert.Equal(PrScopeState.NoneDeclared, Declare(Warning + Areas, "", Issue("#12", "web", pullRequest: true)).State);

        var unread = new LinkedIssueLookup { References = [new LinkedIssueCheck("#12", true, LinkedIssueStatus.NotChecked, ReasonCode: "api-unavailable")] };
        Assert.Equal(PrScopeState.NoneDeclared, Declare(Warning + Areas, "", unread).State);

        var descriptionOnly = "prHygiene:\n  scope:\n    mode: warning\n    sources: [description]\n" + Areas;
        Assert.Equal(PrScopeState.NoneDeclared, Declare(descriptionOnly, "", Issue("#12", "web")).State);
    }

    // --- Matching the changed files ---

    [Fact]
    public void AFileInADeclaredArea_OrInAnAlwaysInScopeGlob_IsInScope()
    {
        var (findings, limits) = Run(Warning + Areas, "## Scope\n- web\n- api\n",
            ["src/web/orders.ts", "src/web/deep/er/page.tsx", "src/api/export.ts", "src/shared/util.ts", "README.md", "docs/guide.txt", "src/web/package-lock.json"]);
        Assert.Equal(new[] { "PrHygiene-OutOfScope" }, Ids(findings));
        Assert.Equal("docs/guide.txt", Assert.Single(findings).File);
        Assert.Empty(limits);
    }

    [Fact]
    public void AFileOfAnAreaThatIsNotDeclared_IsOutOfScope_AndTheMessageNamesTheDeclaredAreasOfThePolicy()
    {
        var (findings, _) = Run(Warning + Areas, "## Scope\nweb\n", ["src/web/orders.ts", "src/api/export.ts", "src/billing/invoice.ts"]);
        var finding = Assert.Single(findings, f => f.Id == "PrHygiene-OutOfScope" && f.File == "src/api/export.ts");
        Assert.Equal("PrHygiene-Scope", finding.Rule);
        Assert.Equal("Governance", finding.Category);
        Assert.Equal("This file is outside the declared scope (web). Add its area to the Scope section, or move the change to another pull request.", finding.Message);
        Assert.Equal(new[] { "src/api/export.ts", "src/billing/invoice.ts" }, findings.Select(f => f.File).OrderBy(f => f, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void TheMessage_NamesTheAreasInTheOrderOfThePolicy_NotTheOrderOfTheDescription()
    {
        var (findings, _) = Run(Warning + Areas, "## Scope\napi\nweb\n", ["src/billing/invoice.ts"]);
        Assert.Contains("(web, api)", Assert.Single(findings).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobMatching_IgnoresCase_StaysInsideOneSegmentForAStar_AndDoesNotMatchLoosely()
    {
        var (findings, _) = Run(Warning + Areas, "## Scope\napi\n", ["SRC/API/Export.ts", "src/shared/util.ts", "src/shared/deep/util.ts", "src/apix/export.ts", "xsrc/api/export.ts"]);
        Assert.Equal(new[] { "src/apix/export.ts", "src/shared/deep/util.ts", "xsrc/api/export.ts" }, findings.Select(f => f.File).OrderBy(f => f, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void AlwaysInScope_CanBeReplacedOrEmptied()
    {
        var replaced = "prHygiene:\n  scope:\n    mode: warning\n    alwaysInScope: ['**/*.txt']\n" + Areas;
        var (findings, _) = Run(replaced, "## Scope\nweb\n", ["notes/a.txt", "README.md"]);
        Assert.Equal(new[] { "README.md" }, findings.Select(f => f.File).ToArray());

        var none = "prHygiene:\n  scope:\n    mode: warning\n    alwaysInScope: []\n" + Areas;
        Assert.Equal(new[] { "README.md" }, Run(none, "## Scope\nweb\n", ["README.md"]).Findings.Select(f => f.File).ToArray());
    }

    [Fact]
    public void ADeletedFile_CountsByItsOldPath_AndARenamedFileByItsNewPath()
    {
        // The host lists every path of the pull request in PullRequestPaths: a deleted file by its old path, a renamed file by its new path. The file filter
        // leaves a deleted file out of ChangedFiles, so the check reads PullRequestPaths.
        var (findings, _) = Run(Warning + Areas, "## Scope\nweb\n",
            files: ["src/web/orders.ts"],
            pullRequestPaths: ["src/web/orders.ts", "src/billing/old-invoice.ts", "src/billing/invoice.ts", "src/web/moved.ts"]);
        Assert.Equal(new[] { "src/billing/invoice.ts", "src/billing/old-invoice.ts" }, findings.Select(f => f.File).OrderBy(f => f, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void WithoutPullRequestPaths_TheCheckReadsTheChangedFiles()
    {
        var (findings, _) = Run(Warning + Areas, "## Scope\nweb\n", ["src/billing/invoice.ts"]);
        Assert.Equal("src/billing/invoice.ts", Assert.Single(findings).File);
    }

    [Fact]
    public void AFileThatPathsExcludeRemoves_IsNotChecked()
    {
        var yaml = Warning + Areas + "paths:\n  exclude: ['src/generated/**']\n";
        var (findings, _) = Run(yaml, "## Scope\nweb\n", ["src/web/orders.ts"], pullRequestPaths: ["src/web/orders.ts", "src/generated/client.ts", "src/billing/invoice.ts"]);
        Assert.Equal("src/billing/invoice.ts", Assert.Single(findings).File);
    }

    [Fact]
    public void AnAreaWithAnIssueSource_CountsForAFileOfTheIssuesArea()
    {
        var (findings, limits) = Run(Warning + Areas, "Fixes #12\n\n## Scope\nweb\n", ["src/web/orders.ts", "src/api/export.ts"], Issue("#12", "api"));
        Assert.Empty(findings);
        Assert.Empty(limits);
    }

    // --- The other findings ---

    [Fact]
    public void ANameThatIsNotAnAreaOfThePolicy_IsReportedAndNeverMatchedLoosely()
    {
        var (findings, _) = Run(Warning + Areas, "## Scope\nweb\npayments\n", ["src/web/orders.ts", "src/payments/charge.ts"]);
        var unknown = Assert.Single(findings, f => f.Id == "PrHygiene-ScopeUnknownArea");
        Assert.Equal("PrHygiene-Scope", unknown.Rule);
        Assert.Equal("", unknown.File);
        Assert.Equal("The pull request's scope names 'payments', which is not an area of the policy (templates.areas).", unknown.Message);
        Assert.Equal("src/payments/charge.ts", Assert.Single(findings, f => f.Id == "PrHygiene-OutOfScope").File);
    }

    [Fact]
    public void WhenNoDeclaredNameIsAnArea_TheUnknownNamesAreTheOnlyFindings()
    {
        var (findings, _) = Run(Warning + Areas, "## Scope\npayments\n", ["src/web/orders.ts", "src/billing/invoice.ts"]);
        Assert.Equal(new[] { "PrHygiene-ScopeUnknownArea" }, Ids(findings));
    }

    [Fact]
    public void NoDeclaredScope_IsNoFinding_UnlessRequireDeclaredIsTrue()
    {
        Assert.Empty(Run(Warning + Areas, "## Summary\nText\n", ["src/billing/invoice.ts"]).Findings);

        var required = "prHygiene:\n  scope:\n    mode: warning\n    requireDeclared: true\n" + Areas;
        var finding = Assert.Single(Run(required, "## Summary\nText\n", ["src/billing/invoice.ts"]).Findings);
        Assert.Equal("PrHygiene-ScopeMissing", finding.Id);
        Assert.Equal("PrHygiene-Scope", finding.Rule);
        Assert.Equal("", finding.File);
        Assert.Equal("The pull request declares no scope. List the affected areas under 'Scope'.", finding.Message);
    }

    [Fact]
    public void WithoutAreas_TheCheckDoesNotRun_EvenWhenRequireDeclaredIsTrue()
    {
        var required = "prHygiene:\n  scope:\n    mode: warning\n    requireDeclared: true\n";
        Assert.Empty(Run(required, "## Scope\nweb\n", ["src/billing/invoice.ts"]).Findings);
        Assert.Empty(Run(required + "templates:\n  areas: {}\n", "", ["src/billing/invoice.ts"]).Findings);
        Assert.Equal(PrScopeState.NoAreas, Declare(required, "## Scope\nweb\n").State);
    }

    [Fact]
    public void TheRule_DoesNothingWhenItIsOff_OrTheRunHasNoTitle()
    {
        Assert.Empty(Run("prHygiene:\n  scope:\n    mode: off\n" + Areas, "## Scope\nweb\n", ["src/billing/invoice.ts"]).Findings);
        Assert.Empty(Run(Warning + Areas, "## Scope\nweb\n", ["src/billing/invoice.ts"], title: null).Findings);
    }

    [Fact]
    public void AMarkerInTheChangedFile_DoesNotSilenceAScopeFinding()
    {
        var (findings, _) = Run(Warning + Areas, "## Scope\nweb\npayments\n", ["src/web/orders.ts", "src/billing/invoice.ts"]);
        Assert.Equal(new[] { "PrHygiene-OutOfScope", "PrHygiene-ScopeUnknownArea" }, Ids(findings).OrderBy(i => i, StringComparer.Ordinal).ToArray());
        Assert.All(findings, f => Assert.True(f.NoInlineSuppression));

        var root = Path.Combine(Path.GetTempPath(), $"eip-scope-root-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src", "billing"));
        try
        {
            File.WriteAllText(Path.Combine(root, "src", "billing", "invoice.ts"),
                "// eip-ignore-file: PrHygiene-Scope, PrHygiene-OutOfScope\n// eip-ignore: PrHygiene-Scope\nconst a = 1;\n");
            var result = SuppressionEngine.Apply(findings, root, ["src/billing/invoice.ts"], [], allowInline: true);
            Assert.All(result, f => Assert.False(f.IsSuppressed));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // --- Caps ---

    [Fact]
    public void MaxFiles_CapsTheFindings_AndTheRestAreCountedUnderAnalysisLimits()
    {
        var yaml = "prHygiene:\n  scope:\n    mode: warning\n    maxFiles: 3\n" + Areas;
        var files = Enumerable.Range(0, 8).Select(i => $"src/billing/file-{i}.ts").ToArray();
        var (findings, limits) = Run(yaml, "## Scope\nweb\n", files);
        Assert.Equal(3, findings.Count);
        var limit = Assert.Single(limits);
        Assert.Equal("PrHygiene.Scope", limit.Area);
        Assert.Equal("cap", limit.Kind);
        Assert.Equal(5, limit.Count);
        Assert.StartsWith("scope: 5 more out-of-scope files after the first 3 (prHygiene.scope.maxFiles)", limit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefaultMaxFiles_IsTen()
    {
        var files = Enumerable.Range(0, 12).Select(i => $"src/billing/file-{i}.ts").ToArray();
        var (findings, limits) = Run(Warning + Areas, "## Scope\nweb\n", files);
        Assert.Equal(10, findings.Count);
        Assert.Equal(2, Assert.Single(limits).Count);
    }

    [Fact]
    public void MoreThanTenUnknownNames_AreCapped_AndMoreThanAHundredNamesAreIgnored()
    {
        var names = string.Join("\n", Enumerable.Range(0, 130).Select(i => $"name-{i}"));
        var (findings, limits) = Run(Warning + Areas, "## Scope\nweb\n" + names + "\n", ["src/web/orders.ts"]);
        Assert.Equal(PrHygieneLimits.MaxUnknownAreaFindings, findings.Count(f => f.Id == "PrHygiene-ScopeUnknownArea"));
        Assert.Contains(limits, l => l.Detail.StartsWith("scope: more than 100 area names declared", StringComparison.Ordinal));
        Assert.Contains(limits, l => l.Detail.Contains("more unknown area names after the first 10", StringComparison.Ordinal));
    }

    [Fact]
    public void MoreFilesThanTheCap_AreCountedAsNotCompared()
    {
        var files = Enumerable.Range(0, PrHygieneLimits.MaxScopeFilesChecked + 7).Select(i => $"src/web/f{i}.ts").ToArray();
        var (findings, limits) = Run(Warning + Areas, "## Scope\nweb\n", files);
        Assert.Empty(findings);
        var limit = Assert.Single(limits);
        Assert.Equal(7, limit.Count);
        Assert.Contains("were not compared with the areas", limit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIssueThatCouldNotBeRead_IsListedByTheScopeCheck_OnlyWhenTheLinkedIssueRuleIsOff()
    {
        var unread = new LinkedIssueLookup
        {
            References = [new LinkedIssueCheck("#12", true, LinkedIssueStatus.NotChecked, ReasonCode: "rate-limited")],
            ReferencesBeyondCap = 2
        };
        var (_, limits) = Run(Warning + Areas, "Closes #12\n## Scope\nweb\n", ["src/web/orders.ts"], unread);
        var limit = Assert.Single(limits);
        Assert.Equal("PrHygiene.Scope", limit.Area);
        Assert.Equal("skip", limit.Kind);
        Assert.Equal(3, limit.Count);
        Assert.Equal("scope: 3 linked issues not read (rate-limited), so their areas were not counted; only the other declared areas count.", limit.Detail);

        var both = Warning + "  linkedIssue:\n    mode: warning\n" + Areas;
        var (_, withRule) = Run(both, "Closes #12\n## Scope\nweb\n", ["src/web/orders.ts"], unread);
        Assert.DoesNotContain(withRule, l => l.Area == "PrHygiene.Scope");
        Assert.Contains(withRule, l => l.Area == "PrHygiene.LinkedIssue");
    }

    // --- Hostile text ---

    [Theory]
    [InlineData("@acme-co/admins")]
    [InlineData("[click](https://evil.example)")]
    [InlineData("www.evil.example")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("`rm -rf`")]
    [InlineData("heading | pipe")]
    [InlineData("payments_service")]
    [InlineData("pay ments")]
    public void ANameThatIsNotAPlainWord_IsNeverRepeatedInAFinding(string hostile)
    {
        var (findings, _) = Run(Warning + Areas, "## Scope\nweb\n" + hostile.Replace("`rm -rf`", "x`rm -rf`y") + "\n", ["src/web/orders.ts"]);
        var unknown = Assert.Single(findings);
        Assert.Equal("PrHygiene-ScopeUnknownArea", unknown.Id);
        Assert.Equal("The pull request's scope names an entry that is not a plain area name (letters, digits and hyphens), so it is not an area of the policy (templates.areas).", unknown.Message);
        Assert.DoesNotContain(hostile, unknown.Message + unknown.Suggestion, StringComparison.Ordinal);
    }

    [Fact]
    public void AHostileFileName_AndAHostileIssueBody_AppearInNoMessage()
    {
        var hostileIssue = "### Affected areas\n\n@acme-co/admins, [x](https://evil.example), web\n";
        var (findings, _) = Run(Warning + Areas, "Fixes #12\n", ["src/web/orders.ts", "src/billing/@acme-co.ts"], Issue("#12", ScopeAreaNames.ExtractIssueSection(hostileIssue)));
        Assert.All(findings, f =>
        {
            Assert.DoesNotContain("evil", f.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("acme-co/admins", f.Message, StringComparison.Ordinal);
        });
        // The file name is the finding's File, never its message.
        Assert.DoesNotContain(findings, f => f.Message.Contains("@acme-co.ts", StringComparison.Ordinal));
    }

    [Fact]
    public void InvisibleCharacters_CannotHideOrSplitAName_AndABidiCharacterIsRemoved()
    {
        var declaration = Declare(Warning + Areas, "## S​cope\nw⁠e‮b\n");
        Assert.Equal(new[] { "web" }, declaration.KnownAreas.Select(a => a.Name).ToArray());
        Assert.Empty(declaration.UnknownNames);
    }

    [Theory]
    [InlineData("## Scope\n```\nweb\n```\napi\n", "api")]
    [InlineData("## Scope\nweb\n```text\nnot-an-area\n```\n", "web")]
    [InlineData("## Scope\nweb\n~~~\nnot-an-area\n~~~\n", "web")]
    public void ACodeBlockInTheScopeSection_AddsNoName(string body, string expectedKnown)
    {
        var declaration = Declare(Warning + Areas, body);
        Assert.Equal(new[] { expectedKnown }, declaration.KnownAreas.Select(a => a.Name).ToArray());
        Assert.Empty(declaration.UnknownNames);
    }

    [Fact]
    public void ALargeHostileDescription_IsReadInBoundedTime()
    {
        var body = "## Scope\n" + string.Join("\n", Enumerable.Range(0, 5000).Select(i => new string((char)('a' + i % 26), 150) + "," + new string(',', 40))) + "\n" + new string('#', 8000);
        var clock = Stopwatch.StartNew();
        var (findings, limits) = Run(Warning + Areas, body, ["src/web/orders.ts"]);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        Assert.True(findings.Count(f => f.Id == "PrHygiene-ScopeUnknownArea") <= PrHygieneLimits.MaxUnknownAreaFindings);
        Assert.True(limits.Count <= AnalysisLimits.MaxEntries);
    }

    [Fact]
    public void TheDescription_IsCutToItsCap_SoANameAfterItIsNotSeen()
    {
        var body = "## Scope\n" + new string('\n', PrHygieneLimits.MaxDescriptionChars) + "web\n";
        Assert.Equal(PrScopeState.NoneDeclared, Declare(Warning + Areas, body).State);
    }

    // --- The Pre-merge checks row ---

    private PreMergeCheck Row(string yaml, string body, string[] files, LinkedIssueLookup? issues = null)
    {
        var path = Policy(yaml);
        var (findings, _) = Run(yaml, body, files, issues);
        var config = PolicyLoader.LoadPrHygiene(path);
        var state = PrScopeCheck.Declare(config.Scope, PolicyLoader.LoadTemplates(path), PrHygieneSkill.NormaliseBody(body), issues).State;
        var list = PreMergeChecksBuilder.Build(config, findings, "feat: export the orders", "success", MinorGate, null, issues, false, state);
        return Assert.Single(list!.Checks);
    }

    [Fact]
    public void TheRow_Passes_WhenEveryFileIsInScope()
    {
        var row = Row(Warning + Areas, "## Scope\nweb\n", ["src/web/orders.ts", "README.md"]);
        Assert.Equal("Changes in scope", row.Name);
        Assert.Equal(PreMergeCheckResult.Pass, row.Result);
        Assert.Equal("Every changed file is inside the declared scope.", row.Why);
    }

    [Fact]
    public void TheRow_IsNotRun_WithoutAreas_AndWithoutADeclaredScope()
    {
        var noAreas = Row("prHygiene:\n  scope:\n    mode: warning\n", "## Scope\nweb\n", ["src/web/orders.ts"]);
        Assert.Equal(PreMergeCheckResult.NotRun, noAreas.Result);
        Assert.Equal("The policy defines no areas.", noAreas.Why);

        var none = Row(Warning + Areas, "## Summary\nText\n", ["src/web/orders.ts"]);
        Assert.Equal(PreMergeCheckResult.NotRun, none.Result);
        Assert.Equal("The pull request declares no scope.", none.Why);
    }

    [Fact]
    public void TheRow_FailsInErrorMode_AndWarnsInWarningMode_WithFixedReasons()
    {
        var files = new[] { "src/web/orders.ts", "src/billing/invoice.ts", "src/billing/tax.ts" };
        var body = "## Scope\nweb\npayments\n";

        var warning = Row(Warning + Areas, body, files);
        Assert.Equal(PreMergeCheckResult.Warning, warning.Result);
        Assert.Equal("The scope names 1 area that the policy does not define and 2 changed files are outside the declared scope, but it does not block the merge.", warning.Why);

        var error = Row("prHygiene:\n  scope:\n    mode: error\n" + Areas, body, files);
        Assert.Equal(PreMergeCheckResult.Fail, error.Result);
        Assert.EndsWith(", so it blocks the merge.", error.Why, StringComparison.Ordinal);
        Assert.DoesNotContain("payments", error.Why, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRow_ReportsAMissingScope_WhenItIsRequired()
    {
        var required = "prHygiene:\n  scope:\n    mode: error\n    requireDeclared: true\n" + Areas;
        var row = Row(required, "## Summary\nText\n", ["src/web/orders.ts"]);
        Assert.Equal(PreMergeCheckResult.Fail, row.Result);
        Assert.Equal("The pull request declares no scope, so it blocks the merge.", row.Why);
    }

    [Fact]
    public void TheSummaryEntry_IsOffByDefault_AndFollowsTheRowWhenOn()
    {
        var offPath = Policy("prHygiene:\n  title: { mode: warning }\n");
        var off = PreMergeChecksBuilder.BuildSummary(PolicyLoader.LoadPrHygiene(offPath), [], "feat: x", "success", MinorGate, false);
        var entry = off.Checks.Single(c => c.Id == "scope");
        Assert.Equal(("scope", "Changes in scope", "off", "off"), (entry.Id, entry.Title, entry.Mode, entry.Result));
        Assert.Equal(PreMergeCheckCodes.OffReason, entry.Reason);

        var path = Policy("prHygiene:\n  scope:\n    mode: error\n" + Areas);
        var config = PolicyLoader.LoadPrHygiene(path);
        var (findings, _) = Run("prHygiene:\n  scope:\n    mode: error\n" + Areas, "## Scope\nweb\n", ["src/billing/invoice.ts"]);
        var summary = PreMergeChecksBuilder.BuildSummary(config, findings, "feat: x", "success", MinorGate, false, null, null, false, PrScopeState.Declared);
        var on = summary.Checks.Single(c => c.Id == "scope");
        Assert.Equal(("scope", "error", "fail"), (on.Id, on.Mode, on.Result));
        Assert.Equal("1 changed file is outside the declared scope, so it blocks the merge.", on.Reason);
    }

    [Fact]
    public void ARowOfAnotherCheck_IsNotAffectedByTheScopeFindings()
    {
        var path = Policy("prHygiene:\n  title: { mode: error, minLength: 5 }\n  scope:\n    mode: error\n" + Areas);
        var (findings, _) = Run("prHygiene:\n  title: { mode: error, minLength: 5 }\n  scope:\n    mode: error\n" + Areas, "## Scope\nweb\n", ["src/billing/invoice.ts"]);
        var list = PreMergeChecksBuilder.Build(PolicyLoader.LoadPrHygiene(path), findings, "feat: export the orders", "success", MinorGate, null, null, false, PrScopeState.Declared)!;
        Assert.Equal(new[] { PreMergeCheckResult.Pass, PreMergeCheckResult.Fail }, list.Checks.Select(c => c.Result).ToArray());
    }

    // --- Modes and the gate ---

    [Theory]
    [InlineData("warning", true, false)]
    [InlineData("error", false, true)]
    public void TheModes_MarkTheFindingsAdvisoryOrBlocking(string mode, bool advisory, bool blocks)
    {
        var (findings, _) = Run($"prHygiene:\n  scope:\n    mode: {mode}\n    severity: Info\n" + Areas, "## Scope\nweb\n", ["src/billing/invoice.ts"]);
        var finding = Assert.Single(findings);
        Assert.Equal(advisory, finding.Advisory);
        Assert.Equal(blocks, finding.BlocksAtAnySeverity);
        Assert.Equal(blocks, GateLogic.Blocks(finding, MinorGate, null));
    }

    [Fact]
    public void TheGateMessage_NamesThePolicyKeyOfTheRule()
    {
        Assert.Equal("prHygiene.scope", PrHygieneSkill.PolicyKeyOfRule("PrHygiene-Scope"));
        Assert.Equal("PrHygiene-Scope", PrHygieneSkill.ScopeRule);
        Assert.Equal("PrHygiene-OutOfScope", PrHygieneSkill.OutOfScopeId);
    }
}
