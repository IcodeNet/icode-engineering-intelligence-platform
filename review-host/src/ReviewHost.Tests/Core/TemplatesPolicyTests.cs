using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>The <c>templates</c> policy section: its keys, the configuration notes, the schema table, the layering and the locks.</summary>
public class TemplatesPolicyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-templates-{Guid.NewGuid():N}");
    private readonly string _checkout;
    private readonly List<string> _composed = new();

    internal const string FullPolicy = """
        templates:
          pullRequest:
            source: policy
            path: .github/pull_request_template.md
            sections:
              - heading: Summary
                required: true
                hint: What does the change do, and why?
              - heading: Scope
                required: true
                hint: Name the affected areas, one per line, from the list in the policy (templates.areas).
              - heading: Testing
                required: true
                placeholder: Describe how you tested the change.
              - heading: Checklist
                required: false
                checkboxes:
                  - No secrets or personal data in the diff
                  - Docs updated for acme-orders-web
          issueForms:
            enabled: true
            directory: .github/ISSUE_TEMPLATE
            forms: [bug, feature, chore]
          areas:
            web: ['src/web/**']
            api: ['src/api/**']
            docs: ['docs/**']
        """;

    public TemplatesPolicyTests()
    {
        _checkout = Path.Combine(_dir, "checkout");
        Directory.CreateDirectory(_checkout);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
        foreach (var path in _composed)
            try { File.Delete(path); } catch { }
    }

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, $"policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    private TemplatesConfig Load(string yaml) => PolicyLoader.LoadTemplates(Write(yaml));

    // --- Keys and defaults ---

    [Fact]
    public void NoSection_GivesTheDefaults()
    {
        var config = Load("gate:\n  advisoryOnly: true\n");

        Assert.False(config.Defined);
        Assert.Equal(TemplateSource.Policy, config.PullRequest.Source);
        Assert.Equal(".github/pull_request_template.md", config.PullRequest.Path);
        Assert.Equal(new[] { "Summary", "Scope", "Testing", "Checklist" }, config.PullRequest.Sections.Select(s => s.Heading));
        Assert.False(config.PullRequest.Sections.Single(s => s.Heading == "Checklist").Required);
        Assert.False(config.IssueForms.Enabled);
        Assert.Equal(".github/ISSUE_TEMPLATE", config.IssueForms.Directory);
        Assert.Equal(new[] { "bug", "feature", "chore" }, config.IssueForms.Forms);
        Assert.Empty(config.Areas);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void FullSection_IsReadWithoutNotes()
    {
        var path = Write(FullPolicy);
        var config = PolicyLoader.LoadTemplates(path);

        Assert.True(config.Defined);
        Assert.Empty(config.Warnings);
        Assert.Empty(PolicyValidator.Validate(path));
        Assert.Empty(PolicyLoader.GetBooleanWarnings(path));
        Assert.Equal(4, config.PullRequest.Sections.Count);
        var testing = config.PullRequest.Sections[2];
        Assert.Equal("Testing", testing.Heading);
        Assert.True(testing.Required);
        Assert.Equal("Describe how you tested the change.", testing.Placeholder);
        Assert.Null(testing.Hint);
        Assert.Equal(new[] { "No secrets or personal data in the diff", "Docs updated for acme-orders-web" }, config.PullRequest.Sections[3].Checkboxes);
        Assert.True(config.IssueForms.Enabled);
        Assert.Equal(new[] { "web", "api", "docs" }, config.Areas.Select(a => a.Name));
        Assert.Equal(new[] { "src/web/**" }, config.Areas[0].Globs);
    }

    [Fact]
    public void RepoFileSource_IsRead_InAnyLetterCase()
    {
        var config = Load("templates:\n  pullRequest:\n    source: Repo-File\n    path: docs/pull_request_template.md\n");

        Assert.Equal(TemplateSource.RepoFile, config.PullRequest.Source);
        Assert.Equal("docs/pull_request_template.md", config.PullRequest.Path);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void UnknownSource_IsANote_AndPolicyApplies()
    {
        var config = Load("templates:\n  pullRequest:\n    source: wiki\n");

        Assert.Equal(TemplateSource.Policy, config.PullRequest.Source);
        Assert.Contains(config.Warnings, w => w.StartsWith("templates.pullRequest.source: 'wiki' is not policy or repo-file; using policy", StringComparison.Ordinal));
    }

    [Fact]
    public void IssueFormsForms_KeepTheBuiltInOrder_AndReportUnknownNames()
    {
        var config = Load("templates:\n  issueForms:\n    enabled: yes\n    forms: [chore, Bug, question]\n");

        Assert.True(config.IssueForms.Enabled);
        Assert.Equal(new[] { "bug", "chore" }, config.IssueForms.Forms);
        Assert.Contains("templates.issueForms.forms[2]: 'question' is not bug, feature or chore; ignored", config.Warnings);
    }

    [Fact]
    public void IssueFormsEnabled_ThatIsNotABoolean_IsReported_AndIsOff()
    {
        var path = Write("templates:\n  issueForms:\n    enabled: maybe\n");

        Assert.False(PolicyLoader.LoadTemplates(path).IssueForms.Enabled);
        Assert.Contains("templates.issueForms.enabled: 'maybe' is not a boolean; using false", PolicyLoader.GetBooleanWarnings(path));
    }

    [Fact]
    public void Sections_ThatCannotBeUsed_AreReportedAndLeftOut()
    {
        var config = Load("""
            templates:
              pullRequest:
                sections:
                  - heading: Summary
                  - heading: summary
                  - heading: ''
                  - heading: Testing
                    required: sometimes
                    hint: Say how --> you tested it
                    placeholder: Describe how you tested the change.
                  - heading: "## Risks"
                    checkboxes: ['', 'Rollback plan written']
            """);

        Assert.Equal(new[] { "Summary", "Testing", "Risks" }, config.PullRequest.Sections.Select(s => s.Heading));
        Assert.Contains(config.Warnings, w => w.StartsWith("templates.pullRequest.sections[1].heading: 'summary' is already the heading of an earlier section", StringComparison.Ordinal));
        Assert.Contains("templates.pullRequest.sections[2].heading: missing or empty; the section is ignored", config.Warnings);
        Assert.Contains("templates.pullRequest.sections[3].required: 'sometimes' is not a boolean; using true", config.Warnings);
        Assert.Contains(config.Warnings, w => w.StartsWith("templates.pullRequest.sections[3].hint: holds '<!--' or '-->'", StringComparison.Ordinal));
        Assert.Contains("templates.pullRequest.sections[4].checkboxes[0]: empty; ignored", config.Warnings);
        var testing = config.PullRequest.Sections[1];
        Assert.True(testing.Required);
        Assert.Null(testing.Hint);
        Assert.Equal(new[] { "Rollback plan written" }, config.PullRequest.Sections[2].Checkboxes);
    }

    [Fact]
    public void Sections_BeyondTheLimit_AreIgnored_AndLongHeadingsAreRefused()
    {
        var yaml = "templates:\n  pullRequest:\n    sections:\n"
            + string.Concat(Enumerable.Range(1, TemplatesLimits.MaxSections + 2).Select(i => $"      - heading: Part {i}\n"))
            .Replace("Part 1\n", "Part 1 " + new string('x', TemplatesLimits.MaxHeadingLength) + "\n");
        var config = Load(yaml);

        Assert.Equal(TemplatesLimits.MaxSections - 1, config.PullRequest.Sections.Count);
        Assert.Contains($"templates.pullRequest.sections[0].heading: longer than {TemplatesLimits.MaxHeadingLength} characters; the section is ignored", config.Warnings);
        Assert.Contains(config.Warnings, w => w.StartsWith($"templates.pullRequest.sections: more than {TemplatesLimits.MaxSections} sections", StringComparison.Ordinal));
    }

    [Fact]
    public void Areas_ThatCannotBeUsed_AreReportedAndLeftOut()
    {
        var config = Load("""
            templates:
              areas:
                web: ['src/web/**']
                Web: ['src/web2/**']
                none: ['src/none/**']
                "two words": ['src/x/**']
                empty: []
                api: ['src/api/**', 'src/shared/api/**']
            """);

        Assert.Equal(new[] { "web", "api" }, config.Areas.Select(a => a.Name));
        Assert.Equal(new[] { "src/api/**", "src/shared/api/**" }, config.Areas[1].Globs);
        Assert.Contains(config.Warnings, w => w.StartsWith("templates.areas.Web: the same name as an earlier area", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("templates.areas.none: 'none' is not allowed as an area name, as a precaution", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("templates.areas.two words: an area name has 1 to 40 letters, digits and hyphens", StringComparison.Ordinal));
        Assert.Contains("templates.areas.empty: no path globs; the area is ignored", config.Warnings);
    }

    [Fact]
    public void Areas_WithTooManyGlobs_AreIgnored()
    {
        var globs = string.Join(", ", Enumerable.Range(1, TemplatesLimits.MaxGlobsPerArea + 1).Select(i => $"'src/{i}/**'"));
        var config = Load($"templates:\n  areas:\n    web: [{globs}]\n");

        Assert.Empty(config.Areas);
        Assert.Contains($"templates.areas.web: more than {TemplatesLimits.MaxGlobsPerArea} globs; the area is ignored", config.Warnings);
    }

    // --- Path refusal ---

    [Theory]
    [InlineData("-p", "it starts with '-', so git could read it as an option")]
    [InlineData("--output=/tmp/x", "it starts with '-', so git could read it as an option")]
    [InlineData(".github/../../etc/passwd", "it contains '..', which could lead outside the repository")]
    [InlineData("..", "it contains '..', which could lead outside the repository")]
    [InlineData("/etc/passwd", "it is absolute; write it relative to the repository root")]
    [InlineData("~/template.md", "it is absolute; write it relative to the repository root")]
    [InlineData("C:/repo/template.md", "it is absolute; write it relative to the repository root")]
    [InlineData(".github\\template.md", "it holds a backslash; write it with '/'")]
    [InlineData(".github//template.md", "it is not a plain relative path such as .github/pull_request_template.md: it has an empty or '.' segment or ends with '/'")]
    [InlineData(".github/", "it is not a plain relative path such as .github/pull_request_template.md: it has an empty or '.' segment or ends with '/'")]
    [InlineData(".github/./template.md", "it is not a plain relative path such as .github/pull_request_template.md: it has an empty or '.' segment or ends with '/'")]
    [InlineData(" .github/template.md", "it starts or ends with white space")]
    [InlineData(".github/template.md ", "it starts or ends with white space")]
    [InlineData(".github/\u200btemplate.md", "it holds a control or invisible character")]
    [InlineData("docs\\..\\x", "it contains '..', which could lead outside the repository")]
    [InlineData("docs\\template.md", "it holds a backslash; write it with '/'")]
    [InlineData(".git/hooks/pre-commit", "it has a '.git' segment, which is git's own data")]
    [InlineData("src/.GIT/config", "it has a '.git' segment, which is git's own data")]
    [InlineData(".github/workflows/ci.yml", "it is under .github/workflows/, where GitHub Actions reads workflows")]
    [InlineData(".GitHub/Workflows/ci.yml", "it is under .github/workflows/, where GitHub Actions reads workflows")]
    public void TemplatePath_ThatIsUnsafe_IsRefused(string path, string reason)
    {
        Assert.Equal(reason, TemplatePaths.Check(path, out var cleaned));
        Assert.Equal("", cleaned);
    }

    [Theory]
    [InlineData(".github/pull_request_template.md", ".github/pull_request_template.md")]
    [InlineData("./docs/pull_request_template.md", "docs/pull_request_template.md")]
    [InlineData("PULL_REQUEST_TEMPLATE.md", "PULL_REQUEST_TEMPLATE.md")]
    public void TemplatePath_ThatIsSafe_IsKept(string path, string expected)
    {
        Assert.Null(TemplatePaths.Check(path, out var cleaned));
        Assert.Equal(expected, cleaned);
    }

    [Theory]
    [InlineData(".github/pull_request_template.md", ".github/pull_request_template.md", ".github/pull_request_template.md")]
    [InlineData("docs/pull_request_template.md", "docs/pull_request_template.md", "docs/pull_request_template.md")]
    [InlineData("pull_request_template.md", "pull_request_template.md", "pull_request_template.md")]
    [InlineData("./.GITHUB/PULL_REQUEST_TEMPLATE.md", ".GITHUB/PULL_REQUEST_TEMPLATE.md", ".github/pull_request_template.md")]
    [InlineData("Docs/Pull_Request_Template.md", "Docs/Pull_Request_Template.md", "docs/pull_request_template.md")]
    [InlineData("PULL_REQUEST_TEMPLATE.md", "PULL_REQUEST_TEMPLATE.md", "pull_request_template.md")]
    public void PullRequestPath_AtAPlaceGitHubReads_KeepsThePolicySpelling_AndWritesTheCanonicalOne(string path, string read, string written)
    {
        // git matches paths with letter case, so a repository's own template is read at the policy's spelling; EIP writes GitHub's spelling.
        Assert.Null(TemplatePaths.CheckPullRequestPath(path, out var cleaned));
        Assert.Equal(read, cleaned);
        Assert.True(TemplatePaths.IsPullRequestLocation(cleaned));
        Assert.Equal(written, TemplatePaths.CanonicalPullRequestPath(cleaned));
    }

    [Theory]
    [InlineData(".github/pull_reque\u017Ft_template.md")] // the long s, which upper-cases to S
    [InlineData(".g\u0131thub/pull_request_template.md")] // the dotless i
    [InlineData(".github/pull_request_template.m\u212A")] // the Kelvin sign, which lower-cases to k
    public void PullRequestPath_WithALookalikeLetter_IsRefused(string path)
    {
        Assert.StartsWith("it holds a character outside ASCII", TemplatePaths.CheckPullRequestPath(path, out var cleaned), StringComparison.Ordinal);
        Assert.Equal("", cleaned);
    }

    [Theory]
    [InlineData(".github/issue_template", ".github/ISSUE_TEMPLATE")]
    [InlineData(".GITHUB/Issue_Template", ".github/ISSUE_TEMPLATE")]
    [InlineData("./.github/ISSUE_TEMPLATE", ".github/ISSUE_TEMPLATE")]
    public void IssueFormsDirectory_IsKept_InTheCanonicalSpelling(string path, string expected)
    {
        Assert.Null(TemplatePaths.CheckIssueFormsDirectory(path, out var cleaned));
        Assert.Equal(expected, cleaned);
    }

    [Fact]
    public void IssueFormsDirectory_WithALookalikeLetter_IsRefused()
    {
        Assert.StartsWith("it holds a character outside ASCII", TemplatePaths.CheckIssueFormsDirectory(".github/\u0131ssue_template", out var cleaned), StringComparison.Ordinal);
        Assert.Equal("", cleaned);
    }

    [Fact]
    public void PolicyPaths_InAnotherLetterCase_AreRenderedAtTheCanonicalPaths()
    {
        var config = Load("templates:\n  pullRequest:\n    path: .GITHUB/PULL_REQUEST_TEMPLATE.md\n  issueForms:\n    enabled: true\n    directory: .GitHub/issue_template\n");

        Assert.Empty(config.Warnings);
        Assert.Equal(".GITHUB/PULL_REQUEST_TEMPLATE.md", config.PullRequest.Path);
        Assert.Equal(".github/ISSUE_TEMPLATE", config.IssueForms.Directory);
        Assert.Equal(
            new[] { ".github/pull_request_template.md", ".github/ISSUE_TEMPLATE/bug.yml", ".github/ISSUE_TEMPLATE/feature.yml", ".github/ISSUE_TEMPLATE/chore.yml" },
            TemplateRenderer.Render(config).Select(f => f.Path));
    }

    [Theory]
    [InlineData(".github/PULL_REQUEST_TEMPLATE/feature.md")]
    [InlineData("src/pull_request_template.md")]
    [InlineData(".github/ISSUE_TEMPLATE/bug.yml")]
    [InlineData("README.md")]
    public void PullRequestPath_ElsewhereIsRefused(string path)
    {
        Assert.StartsWith("GitHub reads a pull request template only at", TemplatePaths.CheckPullRequestPath(path, out var cleaned), StringComparison.Ordinal);
        Assert.Equal("", cleaned);
    }

    [Theory]
    [InlineData(".github/ISSUE_TEMPLATE", null)]
    [InlineData(".github/issue_template", null)]
    [InlineData(".github", "GitHub reads issue forms only from .github/ISSUE_TEMPLATE")]
    [InlineData(".github/workflows", "it is under .github/workflows/, where GitHub Actions reads workflows")]
    [InlineData("docs/forms", "GitHub reads issue forms only from .github/ISSUE_TEMPLATE")]
    public void IssueFormsDirectory_OnlyWhereGitHubReadsThem(string path, string? reason)
    {
        Assert.Equal(reason, TemplatePaths.CheckIssueFormsDirectory(path, out _));
    }

    [Fact]
    public void PolicyPaths_OutsideGitHubsPlaces_AreNotes_AndNothingIsWritten()
    {
        var config = Load("templates:\n  pullRequest:\n    path: .github/workflows/ci.yml\n  issueForms:\n    enabled: true\n    directory: .git/hooks\n");

        Assert.Null(config.PullRequest.Path);
        Assert.Null(config.IssueForms.Directory);
        Assert.Contains("templates.pullRequest.path: '.github/workflows/ci.yml' is refused because it is under .github/workflows/, where GitHub Actions reads workflows; the pull request template is neither written nor read", config.Warnings);
        Assert.Contains("templates.issueForms.directory: '.git/hooks' is refused because it has a '.git' segment, which is git's own data; no issue form is written", config.Warnings);
        Assert.Empty(TemplateRenderer.Render(config));
    }

    [Theory]
    [InlineData(new[] { ".github/pull_request_template.md", ".github/ISSUE_TEMPLATE/bug.yml" }, null)]
    [InlineData(new[] { ".github/ISSUE_TEMPLATE/bug.yml", ".github/issue_template/BUG.yml" }, "it is not a place where GitHub reads")]
    [InlineData(new[] { ".github/ISSUE_TEMPLATE/bug.yml", ".github/issue_template/bug.yml" }, "it collides with")]
    [InlineData(new[] { ".github/ISSUE_TEMPLATE", ".github/ISSUE_TEMPLATE/bug.yml" }, "it is not a place where GitHub reads")]
    [InlineData(new[] { ".github/workflows/ci.yml" }, "where GitHub Actions reads workflows")]
    [InlineData(new[] { ".git/config" }, "git's own data")]
    [InlineData(new[] { "docs/notes.md" }, "it is not a place where GitHub reads")]
    public void RenderTargets_MustBeGitHubsPlaces_AndMustNotCollide(string[] paths, string? problem)
    {
        var result = TemplatePaths.TargetProblem(paths);

        if (problem == null)
            Assert.Null(result);
        else
            Assert.Contains(problem, result);
    }

    // --- Markdown injection ---

    [Fact]
    public void CommentMarks_AndBlockStarts_AreRefusedInEveryField()
    {
        var config = Load("""
            templates:
              pullRequest:
                sections:
                  - heading: "Summary <!-- hidden"
                  - heading: Testing
                    placeholder: "# Not a heading"
                    checkboxes: ["Done -->", "Reviewed"]
                  - heading: Notes
                    placeholder: "```"
                  - heading: Risks
                    placeholder: "~~~ shell"
                  - heading: Rollout
                    placeholder: "- [ ] Smuggled checkbox"
                  - heading: Links
                    placeholder: "* [x] Ticked already"
                  - heading: Context
                    placeholder: "Text that only mentions # and - [ ] later"
            """);

        Assert.Equal(new[] { "Testing", "Notes", "Risks", "Rollout", "Links", "Context" }, config.PullRequest.Sections.Select(s => s.Heading));
        Assert.Contains(config.Warnings, w => w.StartsWith("templates.pullRequest.sections[0].heading: holds '<!--' or '-->'", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("templates.pullRequest.sections[1].checkboxes[0]: holds '<!--' or '-->'", StringComparison.Ordinal));
        foreach (var i in new[] { 1, 2, 3, 4, 5 })
            Assert.Contains(config.Warnings, w => w.StartsWith($"templates.pullRequest.sections[{i}].placeholder: starts with '#', a code fence", StringComparison.Ordinal));
        Assert.All(config.PullRequest.Sections.Take(5), s => Assert.Null(s.Placeholder));
        Assert.Equal(new[] { "Reviewed" }, config.PullRequest.Sections[0].Checkboxes);
        Assert.Equal("Text that only mentions # and - [ ] later", config.PullRequest.Sections[5].Placeholder);
    }

    [Theory]
    [InlineData("<pre>")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<details><summary>More</summary>")]
    [InlineData("1. [ ] Numbered checkbox")]
    [InlineData("2) [x] Numbered and ticked")]
    [InlineData("10.[ ] No space")]
    public void Placeholder_ThatOpensAnHtmlBlock_OrANumberedCheckbox_IsRefused(string placeholder)
    {
        var config = Load($"templates:\n  pullRequest:\n    sections:\n      - heading: Testing\n        placeholder: '{placeholder}'\n");

        Assert.Null(Assert.Single(config.PullRequest.Sections).Placeholder);
        var advice = placeholder.StartsWith('<') ? "; to keep it, write it without the leading '<', for example 'Describe the change'" : "";
        Assert.Contains("templates.pullRequest.sections[0].placeholder: starts with '#', a code fence (``` or ~~~), '<' (an HTML block such as <pre>) or a checkbox ('- [ ]' or '1. [ ]'), so it would change the template's structure instead of being example text; ignored" + advice, config.Warnings);
    }

    [Theory]
    [InlineData("1. Run the tests")]
    [InlineData("Compare a < b in the text")]
    [InlineData("Step 1. [ ] later in the line")]
    public void Placeholder_ThatOnlyMentionsTheMarksLater_IsKept(string placeholder)
    {
        Assert.False(TemplatesPolicyLoader.StartsABlock(placeholder));
    }

    // --- Area names ---

    [Fact]
    public void AreaNames_ThatLookLikeOtherYamlValues_StayText_AndRenderQuoted()
    {
        var path = Write("templates:\n  areas:\n    true: ['src/flags/**']\n    123: ['src/numbers/**']\n    null: ['src/null/**']\n");
        var config = PolicyLoader.LoadTemplates(path);

        Assert.Equal(new[] { "true", "123", "null" }, config.Areas.Select(a => a.Name));
        var form = TemplateRenderer.RenderIssueForm("bug", config.Areas);
        Assert.Contains("        - \"true\"\n        - \"123\"\n        - \"null\"\n", form);
        var options = ((List<object>)((Dictionary<object, object>)((List<object>)new YamlDotNet.Serialization.DeserializerBuilder().Build()
            .Deserialize<Dictionary<string, object>>(form)["body"]).Cast<Dictionary<object, object>>().Last()["attributes"])["options"]);
        Assert.Equal(new object[] { "true", "123", "null" }, options);
    }

    [Theory]
    [InlineData("-web")]
    [InlineData("web_ui")]
    public void AreaName_MustStartWithALetterOrDigit_AndHoldOnlyLettersDigitsAndHyphens(string name)
    {
        var config = Load($"templates:\n  areas:\n    '{name}': ['src/**']\n");

        Assert.Empty(config.Areas);
        Assert.Contains(config.Warnings, w => w.Contains("starts with a letter or digit", StringComparison.Ordinal));
    }

    [Fact]
    public void RefusedPolicyPaths_AreInfoNotes_AndNothingIsWrittenOrRead()
    {
        var path = Write("templates:\n  pullRequest:\n    source: repo-file\n    path: -c\n  issueForms:\n    enabled: true\n    directory: ../outside\n");
        var config = PolicyLoader.LoadTemplates(path);

        Assert.Null(config.PullRequest.Path);
        Assert.Null(config.IssueForms.Directory);
        Assert.Contains("templates.pullRequest.path: '-c' is refused because it starts with '-', so git could read it as an option; the pull request template is neither written nor read", config.Warnings);
        Assert.Contains("templates.issueForms.directory: '../outside' is refused because it contains '..', which could lead outside the repository; no issue form is written", config.Warnings);
        Assert.Empty(TemplateRenderer.Render(config));
        Assert.Equal(EffectiveTemplateStatus.PathRefused, EffectiveTemplate.Resolve(config, new ThrowingReader()).Status);

        // The review run turns the notes into Info EIP-Config findings, which never gate.
        var findings = ConfigFindings.FromWarnings(ReviewHost.PolicyDiagnostics.FeatureWarnings(path)).ToList();
        Assert.Contains(findings, f => f.Rule == GateLogic.ConfigurationRule && f.Severity == ReviewHost.Contracts.Severity.Info && f.Message.StartsWith("templates.pullRequest.path:", StringComparison.Ordinal));
    }

    private sealed class ThrowingReader : IBaseCommitReader
    {
        public BaseFileResult Read(string path) => throw new InvalidOperationException("a refused path must not be read");
    }

    // --- Schema table and validator ---

    [Fact]
    public void Validator_ReportsUnknownKeys_AndValuesOfTheWrongShape()
    {
        var path = Write("""
            templates:
              pullRequest:
                sections:
                  - heading: Summary
                    minChars: 10
              issueForms:
                labels: [bug]
              areas:
                web: src/web/**
                api: [['src/api/**']]
            """);
        var warnings = PolicyValidator.Validate(path);

        Assert.Contains("templates.pullRequest.sections[0].minChars: unknown key; ignored", warnings);
        Assert.Contains("templates.issueForms.labels: unknown key; ignored", warnings);
        Assert.Contains(warnings, w => w.StartsWith("templates.areas.web: expected a list, found a single value", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.StartsWith("templates.areas.api[0]: expected a string, found a list", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_ReportsAreasThatAreNotAMap()
    {
        var warnings = PolicyValidator.Validate(Write("templates:\n  areas: [web, api]\n"));

        Assert.Contains(warnings, w => w.StartsWith("templates.areas: expected a map, found a list", StringComparison.Ordinal));
    }

    [Fact]
    public void TemplatesIsASection_OfTheOverlayAndTheSchemaTable()
    {
        Assert.Contains("templates", PolicySchema.SectionNames);
        Assert.Empty(OrgPolicyLayer.GetLockWarnings(["templates.pullRequest.source", "templates.areas.web", "templates.issueForms.enabled", "templates"]));
        Assert.Single(OrgPolicyLayer.GetLockWarnings(["templates.pullRequest.layout"]));
    }

    // --- Layering and locks ---

    private OrgPolicyDocument LoadOrg(string yaml)
    {
        var path = Path.Combine(_dir, $"org-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        Assert.Null(OrgPolicyLayer.Load(_checkout, path, out var document));
        return document!;
    }

    private TemplatesConfig Compose(string baseYaml, string orgYaml, string repoYaml, out IReadOnlyList<string> violations)
    {
        var effective = OrgPolicyLayer.Compose(Write(baseYaml), LoadOrg(orgYaml), Write(repoYaml), out violations, out var refusal, _ => { });
        _composed.Add(effective);
        Assert.Null(refusal);
        return PolicyLoader.LoadTemplates(effective);
    }

    [Fact]
    public void Layers_MergeKeyByKey_AreasAddUp_AndListsAreReplacedByTheHigherLayer()
    {
        var config = Compose(
            "templates:\n  issueForms:\n    enabled: false\n  areas:\n    docs: ['docs/**']\n",
            "templates:\n  issueForms:\n    enabled: true\n  areas:\n    web: ['src/web/**']\n  pullRequest:\n    sections:\n      - heading: Summary\n      - heading: Testing\n",
            "templates:\n  areas:\n    api: ['src/api/**']\n    web: ['apps/web/**']\n  pullRequest:\n    sections:\n      - heading: Why\n",
            out var violations);

        Assert.Empty(violations);
        Assert.True(config.IssueForms.Enabled);                        // organisation over base
        Assert.Equal(new[] { "docs", "web", "api" }, config.Areas.Select(a => a.Name)); // a map merges key by key
        Assert.Equal(new[] { "apps/web/**" }, config.Areas.Single(a => a.Name == "web").Globs); // the repository value of one area wins
        Assert.Equal(new[] { "Why" }, config.PullRequest.Sections.Select(s => s.Heading));       // a list is replaced whole
    }

    [Fact]
    public void LockedSource_KeepsTheOrganisationValue_AndTheRepositoryValueIsAViolation()
    {
        var config = Compose(
            "templates:\n  pullRequest:\n    source: policy\n",
            "templates:\n  pullRequest:\n    source: policy\nlocked:\n  - templates.pullRequest.source\n",
            "templates:\n  pullRequest:\n    source: repo-file\n    path: docs/pull_request_template.md\n",
            out var violations);

        Assert.Equal(new[] { "templates.pullRequest.source" }, violations);
        Assert.Equal(TemplateSource.Policy, config.PullRequest.Source);
        Assert.Equal("docs/pull_request_template.md", config.PullRequest.Path); // an unlocked key of the same map still applies
    }

    [Fact]
    public void LockedArea_KeepsTheOrganisationGlobs_WhileTheRepositoryCanStillAddAreas()
    {
        var config = Compose(
            "schemaVersion: \"1.0\"\n",
            "templates:\n  areas:\n    web: ['src/web/**']\nlocked:\n  - templates.areas.web\n",
            "templates:\n  areas:\n    web: ['**']\n    api: ['src/api/**']\n",
            out var violations);

        Assert.Equal(new[] { "templates.areas.web" }, violations);
        Assert.Equal(new[] { "src/web/**" }, config.Areas.Single(a => a.Name == "web").Globs);
        Assert.Contains(config.Areas, a => a.Name == "api");
    }

    [Fact]
    public void LockedSection_KeepsTheWholeOrganisationSection()
    {
        var config = Compose(
            "schemaVersion: \"1.0\"\n",
            "templates:\n  issueForms:\n    enabled: true\nlocked:\n  - templates\n",
            "templates:\n  issueForms:\n    enabled: false\n  pullRequest:\n    source: repo-file\n",
            out var violations);

        Assert.Equal(new[] { "templates" }, violations);
        Assert.True(config.IssueForms.Enabled);
        Assert.Equal(TemplateSource.Policy, config.PullRequest.Source);
    }
}
