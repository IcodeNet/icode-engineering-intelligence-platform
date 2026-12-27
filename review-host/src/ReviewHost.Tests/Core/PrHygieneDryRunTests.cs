using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;
using ReviewHost.Tests.Golden;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// <c>ReviewHost --dry-run-pr-hygiene</c>: the arguments and exit codes, a pass, each failing check, the checks that are "not run", parity with the PrHygiene check
/// of a real run on the golden cases, the safety of the input files, and that nothing is written.
/// </summary>
[Collection("IssueTokenEnvironment")]
public class PrHygieneDryRunTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), $"eip-dryrun-{Guid.NewGuid():N}");
    private readonly string _cwd;

    public PrHygieneDryRunTests()
    {
        _cwd = Path.Combine(_parent, "work");
        Directory.CreateDirectory(_cwd);
    }

    public void Dispose()
    {
        try { Directory.Delete(_parent, true); } catch { }
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_cwd, name);
        File.WriteAllText(path, content);
        return path;
    }

    private (int Exit, string Out, string Err) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = PolicyCommands.Run(args, output, error, _cwd, _ => null);
        return (exit, output.ToString(), error.ToString());
    }

    private (int Exit, string Out, string Err) Try(string rule, string title, string body)
    {
        Write("rule.yml", rule);
        Write("title.txt", title + "\n");
        Write("body.txt", body);
        return Run("--dry-run-pr-hygiene", "rule.yml", "--title-file", "title.txt", "--body-file", "body.txt");
    }

    private const string Gating = "gate:\n  failThreshold: Minor\n  advisoryOnly: false\n";

    // --- Arguments ---

    [Fact]
    public void Arguments_AreParsed_AlsoWithEqualsSigns()
    {
        var parsed = PolicyCommandLine.Parse(["--dry-run-pr-hygiene=r.yml", "--title-file=t.txt", "--body-file", "b.txt"]);

        Assert.Null(parsed.Error);
        Assert.Equal(PolicyCommandKind.DryRunPrHygiene, parsed.Kind);
        Assert.Equal("r.yml", parsed.RuleFile);
        Assert.Equal("t.txt", parsed.TitleFile);
        Assert.Equal("b.txt", parsed.BodyFile);
        Assert.True(PolicyCommandLine.IsPolicyCommand(["--dry-run-pr-hygiene=r.yml"]));
    }

    [Theory]
    [InlineData("needs a rule file", "--dry-run-pr-hygiene")]
    [InlineData("needs a rule file", "--dry-run-pr-hygiene --title-file t --body-file b")]
    [InlineData("needs --title-file", "--dry-run-pr-hygiene r.yml --body-file b")]
    [InlineData("needs --body-file", "--dry-run-pr-hygiene r.yml --title-file t")]
    [InlineData("--title-file needs a value", "--dry-run-pr-hygiene r.yml --title-file --body-file b")]
    [InlineData("given more than once", "--dry-run-pr-hygiene r.yml --title-file t --title-file u --body-file b")]
    [InlineData("do not apply", "--dry-run-pr-hygiene r.yml --title-file t --body-file b --policy p.yml")]
    [InlineData("do not apply", "--dry-run-pr-hygiene r.yml --title-file t --body-file b --force")]
    [InlineData("cannot be combined", "--dry-run-pr-hygiene r.yml --explain-policy")]
    [InlineData("cannot be combined", "--init-policy --dry-run-pr-hygiene r.yml")]
    [InlineData("belong to --dry-run-pr-hygiene", "--explain-policy --title-file t")]
    [InlineData("belong to --dry-run-pr-hygiene", "--init-policy --body-file b")]
    [InlineData("unknown argument", "--dry-run-pr-hygiene r.yml --title-file t --body-file b extra")]
    public void Arguments_ThatAreNotValid_AreReported(string expected, string arguments)
    {
        var parsed = PolicyCommandLine.Parse(arguments.Split(' '));

        Assert.NotNull(parsed.Error);
        Assert.Contains(expected, parsed.Error);
    }

    [Fact]
    public void InvalidArguments_ExitWithUsage_AndTheUsageExplainsTheExitCodes()
    {
        var (exit, output, error) = Run("--dry-run-pr-hygiene", "rule.yml");

        Assert.Equal(PolicyCommands.ExitUsage, exit);
        Assert.Equal("", output);
        Assert.Contains("Usage:", error);
        Assert.Contains("--dry-run-pr-hygiene <rule.yml> --title-file <file> --body-file <file>", error);
        Assert.Contains("3 only for --dry-run-pr-hygiene", error);
    }

    // --- A pass, and each failing check ---

    [Fact]
    public void AGoodPullRequest_PassesEveryCheck_AndExitsWithZero()
    {
        var (exit, output, error) = Try(Gating + """
            prHygiene:
              title: { enabled: true, minLength: 12, pattern: '^(feat|fix|docs|chore|refactor)(\([a-z0-9-]+\))?: .+' }
              description: { enabled: true, minLength: 30, requiredLines: ['## Summary'] }
              linkedWorkItem: { enabled: true, patterns: ['ACME-[0-9]+'] }
            """, "refactor(orders): name the exported ids", "## Summary\nNames the exported order ids before joining them.\n\nRefs ACME-77\n");

        Assert.Equal(PolicyCommands.ExitOk, exit);
        Assert.Equal("", error);
        Assert.Contains("Pre-merge checks (3 passed)", output);
        Assert.Contains("Findings (0):", output);
        Assert.Contains("Exit code 0", output);
        Assert.Contains("Nothing was saved", output);
    }

    [Theory]
    [InlineData("title: { enabled: true, minLength: 40 }", "Short title", "", "PrHygiene-TitleTooShort", "PR title")]
    [InlineData("title: { enabled: true, minLength: 0, pattern: '^feat: .+' }", "Update export of orders", "", "PrHygiene-TitlePattern", "PR title")]
    [InlineData("description: { enabled: true }", "A good enough title", "", "PrHygiene-DescriptionEmpty", "PR description")]
    [InlineData("description: { enabled: true, minLength: 100 }", "A good enough title", "Tidies it.", "PrHygiene-DescriptionTooShort", "PR description")]
    [InlineData("description: { enabled: true, minLength: 0, requiredLines: ['## Summary'] }", "A good enough title", "Tidies the export.", "PrHygiene-DescriptionMissingLine", "PR description")]
    [InlineData("linkedWorkItem: { enabled: true }", "A good enough title", "Tidies the export.", "PrHygiene-NoWorkItem", "Linked work item")]
    [InlineData("linkedIssue: { enabled: true }", "A good enough title", "Tidies the export.", "PrHygiene-LinkedIssueMissing", "Linked issue state")]
    public void EachFailingCheck_IsReported_AndExitsWithThree(string rule, string title, string body, string id, string check)
    {
        var (exit, output, _) = Try(Gating + "prHygiene:\n  " + rule + "\n", title, body);

        Assert.Equal(PolicyCommands.ExitWouldBlock, exit);
        Assert.Contains(id, output);
        Assert.Matches($@"{check}\s+fail", output);
        Assert.Contains("blocks the merge", output);
        Assert.Contains("Exit code 3", output);
    }

    [Fact]
    public void AWarningModeRule_ShowsAWarning_AndExitsWithZero()
    {
        var (exit, output, _) = Try(Gating + "prHygiene:\n  title: { mode: warning, minLength: 40 }\n", "Short title", "");

        Assert.Equal(PolicyCommands.ExitOk, exit);
        Assert.Matches(@"PR title\s+warning", output);
        Assert.Contains("does not block the merge", output);
    }

    [Fact]
    public void AnErrorModeRule_Fails_AtAnySeverity()
    {
        var (exit, output, _) = Try("prHygiene:\n  title: { mode: error, minLength: 40, severity: Info }\n", "Short title", "");

        Assert.Equal(PolicyCommands.ExitWouldBlock, exit);
        Assert.Matches(@"PR title\s+fail", output);
    }

    [Fact]
    public void AGatelessRuleFile_IsJudgedAsAGatingRun()
    {
        var (exit, output, _) = Try("prHygiene:\n  title: { enabled: true, minLength: 40, severity: Blocker }\n", "Short title", "");

        Assert.Equal(PolicyCommands.ExitWouldBlock, exit);
        Assert.Contains("advisoryOnly is set to false", output);
    }

    [Fact]
    public void ScopeFindingsThatNeedOnlyTheDescription_AreReported()
    {
        const string rule = Gating + """
            prHygiene:
              scope: { enabled: true, requireDeclared: true }
            templates:
              areas:
                web: ['src/web/**']
            """;

        var unknown = Try(rule, "A good enough title", "## Scope\nweb\nbilling\n");
        Assert.Equal(PolicyCommands.ExitWouldBlock, unknown.Exit);
        Assert.Contains("PrHygiene-ScopeUnknownArea", unknown.Out);

        var missing = Try(rule, "A good enough title", "Tidies it.\n");
        Assert.Equal(PolicyCommands.ExitWouldBlock, missing.Exit);
        Assert.Contains("PrHygiene-ScopeMissing", missing.Out);
    }

    [Fact]
    public void TemplateSections_AreJudgedWhenTheTemplateIsInTheRuleFile()
    {
        const string rule = Gating + """
            prHygiene:
              description: { mode: error, minLength: 0, template: { enabled: true } }
            templates:
              pullRequest:
                sections:
                  - { heading: Summary, required: true }
                  - { heading: Testing, required: true, placeholder: Describe how you tested the change. }
            """;

        var (exit, output, _) = Try(rule, "A good enough title", "## Summary\nNames the ids.\n\n## Testing\nDescribe how you tested the change.\n");

        Assert.Equal(PolicyCommands.ExitWouldBlock, exit);
        Assert.Contains("PrHygiene-DescriptionPlaceholder", output);
    }

    // --- Not run ---

    [Fact]
    public void TheLinkedIssueCheck_IsNotRun_WhenAnIssueIsReferenced()
    {
        var (exit, output, _) = Try(Gating + "prHygiene:\n  linkedIssue: { enabled: true }\n", "A good enough title", "Closes #123\n");

        Assert.Equal(PolicyCommands.ExitOk, exit);
        Assert.Matches(@"Linked issue state\s+not run", output);
        Assert.Contains("needs the GitHub API", output);
        Assert.Contains("Not run in a dry run:", output);
        Assert.Contains("#123", output);
        Assert.Contains("Pre-merge checks (1 not run)", output);
    }

    [Fact]
    public void TheScopeCheck_IsNotRunOnFiles_AndTheMissingScopeIsNotGuessedWhenAnIssueMayDeclareIt()
    {
        const string rule = Gating + """
            prHygiene:
              scope: { enabled: true, requireDeclared: true }
            templates:
              areas:
                web: ['src/web/**']
            """;

        var declared = Try(rule, "A good enough title", "## Scope\nweb\n");
        Assert.Equal(PolicyCommands.ExitOk, declared.Exit);
        Assert.Matches(@"Changes in scope\s+not run", declared.Out);
        Assert.Contains("needs git", declared.Out);

        var viaIssue = Try(rule, "A good enough title", "Closes #7\n");
        Assert.Equal(PolicyCommands.ExitOk, viaIssue.Exit);
        Assert.DoesNotContain("PrHygiene-ScopeMissing", viaIssue.Out);
        Assert.Contains("linked issue", viaIssue.Out);
    }

    [Fact]
    public void TheRepositoryTemplate_IsNotRead_AndTheRowSaysSo()
    {
        const string rule = Gating + "prHygiene:\n  description: { enabled: true, minLength: 0, template: { enabled: true } }\ntemplates:\n  pullRequest:\n    source: repo-file\n";

        var (exit, output, _) = Try(rule, "A good enough title", "Some text.\n");

        Assert.Equal(PolicyCommands.ExitOk, exit);
        Assert.Contains("repository's own pull request template were not checked", output);
        Assert.Contains("Not run in a dry run:", output);
    }

    [Fact]
    public void TheDocstringCheck_IsNotRun_BecauseADryRunHasNoDiff()
    {
        var (exit, output, _) = Try(Gating + "prHygiene:\n  docstrings: { mode: error }\n", "A good enough title", "Some text.\n");

        Assert.Equal(PolicyCommands.ExitOk, exit);
        Assert.Matches(@"Docstring coverage\s+not run", output);
        Assert.Contains(PrHygieneDryRunCommand.DocstringsNotRunWhy, output);
        Assert.Contains("Not run in a dry run:", output);
        Assert.Contains("Findings (0):", output);
    }

    [Fact]
    public void RulesThatAreOff_AreListed()
    {
        var (_, output, _) = Try("prHygiene:\n  title: { enabled: true }\n", "A good enough title", "");

        Assert.Contains("Rules that are off in this file, so they were not tried: prHygiene.description, prHygiene.linkedWorkItem, prHygiene.linkedIssue, prHygiene.scope, prHygiene.docstrings.", output);
    }

    // --- Parity with the PrHygiene check of a real run ---

    [Theory]
    [InlineData("case-38-pr-hygiene-rules-fail")]
    [InlineData("case-39-pr-hygiene-rules-pass")]
    [InlineData("case-55-pre-merge-checks-mixed-results")]
    public void TheFindings_AreThoseOfTheGoldenCase(string caseName)
    {
        var loaded = GoldenTestRunner.LoadCase(caseName)!.Value;
        var input = loaded.Input;
        var rule = Write("rule.yml", input.PolicyYaml);

        var result = PrHygieneDryRunCommand.Evaluate(rule, input.PrTitle!, input.PrBody!, _cwd)!;

        Assert.Equal(loaded.Expected.Select(e => e.Id).OrderBy(i => i, StringComparer.Ordinal), result.Findings.Select(f => f.Id).OrderBy(i => i, StringComparer.Ordinal));
        var real = new PrHygieneSkill().Evaluate(new ReviewContext { RepoRoot = _cwd, PolicyPath = rule, PrTitle = input.PrTitle, PrBody = input.PrBody });
        Assert.Equal(real.Select(f => (f.Id, f.Message)), result.Findings.Select(f => (f.Id, f.Message)));
    }

    [Fact]
    public void TheTable_IsTheOneOfTheGoldenCase()
    {
        var loaded = GoldenTestRunner.LoadCase("case-55-pre-merge-checks-mixed-results")!.Value;
        var rule = Write("rule.yml", loaded.Input.PolicyYaml);

        var result = PrHygieneDryRunCommand.Evaluate(rule, loaded.Input.PrTitle!, loaded.Input.PrBody!, _cwd)!;
        var lines = new List<string>();
        PreMergeChecksMarkdown.AppendSection(lines, result.Checks);

        Assert.Equal(GoldenTestRunner.LoadExpectedPreMergeChecks("case-55-pre-merge-checks-mixed-results"), GoldenTestRunner.NormaliseSnapshot(string.Join("\n", lines)));
    }

    [Theory]
    [InlineData("case-38-pr-hygiene-rules-fail", PolicyCommands.ExitWouldBlock)]
    [InlineData("case-39-pr-hygiene-rules-pass", PolicyCommands.ExitOk)]
    public void TheExitCode_IsTheGateOfTheGoldenCase(string caseName, int expected)
    {
        var input = GoldenTestRunner.LoadCase(caseName)!.Value.Input;

        var (exit, _, _) = Try(input.PolicyYaml, input.PrTitle!, input.PrBody!);

        Assert.Equal(expected, exit);
    }

    [Fact]
    public void InvisibleCharacters_AreRemovedFromTheDescription_AsInARun()
    {
        const string rule = Gating + "prHygiene:\n  description: { enabled: true, minLength: 0, requiredLines: ['## Summary'] }\n";

        var (exit, output, _) = Try(rule, "A good enough title", "## Sum\u200Bmary\nText.\n");

        Assert.Equal(PolicyCommands.ExitOk, exit);
        Assert.Contains("Pre-merge checks (1 passed)", output);
    }

    [Fact]
    public void ALongDescription_IsCutLikeInARun_AndTheNoteSaysSo()
    {
        const string rule = Gating + "prHygiene:\n  description: { enabled: true, minLength: 0, requiredLines: ['## Late heading'] }\n";
        var body = new string('x', PrHygieneDryRunCommand.MaxDescriptionCharacters) + "\n## Late heading\n";

        var (exit, output, _) = Try(rule, "A good enough title", body);

        Assert.Equal(PolicyCommands.ExitWouldBlock, exit);
        Assert.Contains("The description was cut", output);
    }

    // --- Inputs ---

    [Fact]
    public void AnInputFileThatIsMissing_IsRefused()
    {
        Write("rule.yml", "prHygiene:\n  title: { enabled: true }\n");
        Write("title.txt", "A good enough title\n");

        var (exit, _, error) = Run("--dry-run-pr-hygiene", "rule.yml", "--title-file", "title.txt", "--body-file", "nope.txt");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("it was not found", error);
    }

    [Fact]
    public void AFileOverTheSizeCap_IsRefused()
    {
        Write("rule.yml", "prHygiene:\n  title: { enabled: true }\n");
        Write("title.txt", "A good enough title\n");
        Write("body.txt", new string('x', (int)PrHygieneDryRunCommand.MaxTextFileBytes + 1));

        var (exit, _, error) = Run("--dry-run-pr-hygiene", "rule.yml", "--title-file", "title.txt", "--body-file", "body.txt");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("larger than 256 KB", error);
    }

    [SymlinkFact]
    public void ASymbolicLinkAsAnInput_IsRefused()
    {
        var real = Write("real-title.txt", "A good enough title\n");
        File.CreateSymbolicLink(Path.Combine(_cwd, "title.txt"), real);
        Write("rule.yml", "prHygiene:\n  title: { enabled: true }\n");
        Write("body.txt", "");

        var (exit, _, error) = Run("--dry-run-pr-hygiene", "rule.yml", "--title-file", "title.txt", "--body-file", "body.txt");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("symbolic link", error);
    }

    [Fact]
    public void ADirectoryAsAnInput_IsRefused()
    {
        Directory.CreateDirectory(Path.Combine(_cwd, "dir"));
        Write("rule.yml", "prHygiene:\n  title: { enabled: true }\n");
        Write("body.txt", "");

        var (exit, _, error) = Run("--dry-run-pr-hygiene", "rule.yml", "--title-file", "dir", "--body-file", "body.txt");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("not a regular file", error);
    }

    [Fact]
    public void ATitleOfSeveralLines_OrNone_IsRefused()
    {
        Write("rule.yml", "prHygiene:\n  title: { enabled: true }\n");
        Write("body.txt", "");

        Write("title.txt", "one\ntwo\n");
        var several = Run("--dry-run-pr-hygiene", "rule.yml", "--title-file", "title.txt", "--body-file", "body.txt");
        Assert.Equal(PolicyCommands.ExitRefused, several.Exit);
        Assert.Contains("more than one line", several.Err);

        Write("title.txt", "\n");
        var none = Run("--dry-run-pr-hygiene", "rule.yml", "--title-file", "title.txt", "--body-file", "body.txt");
        Assert.Equal(PolicyCommands.ExitRefused, none.Exit);
        Assert.Contains("title file is empty", none.Err);
    }

    [Fact]
    public void ARuleFileWithNoRuleOn_IsRefused()
    {
        var (exit, _, error) = Try("gate:\n  failThreshold: Minor\n", "A good enough title", "");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("turns on no prHygiene rule", error);
    }

    [Fact]
    public void ARuleFileThatIsNotYaml_IsRefused()
    {
        var (exit, _, error) = Try("prHygiene: [unclosed\n", "A good enough title", "");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("YAML", error);
    }

    // --- No writes ---

    [Fact]
    public void TheCommand_WritesNoFileInItsFolders_AndLeavesTheRuleFileAsItWas()
    {
        // The system temp folder is not snapshotted: other tests write there in parallel. The folders of the command's inputs are.
        const string rule = Gating + "prHygiene:\n  title: { enabled: true, minLength: 40 }\n  linkedIssue: { enabled: true }\n";
        Write("rule.yml", rule);
        Write("title.txt", "Short\n");
        Write("body.txt", "Closes #5\n");
        var before = Directory.GetFileSystemEntries(_parent, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(_cwd, "rule.yml"));

        Run("--dry-run-pr-hygiene", "rule.yml", "--title-file", "title.txt", "--body-file", "body.txt");

        Assert.Equal(before, Directory.GetFileSystemEntries(_parent, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).ToList());
        Assert.Equal(rule, File.ReadAllText(Path.Combine(_cwd, "rule.yml")));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(_cwd, "rule.yml")));
    }

    [Fact]
    public void TheCommand_IgnoresTheEnvironment_AndHasNoNetworkClient()
    {
        // A closing reference would be read through the GitHub API in a run. The command has no HTTP client, so the reference is "not run" and the result does not depend on the settings.
        Write("rule.yml", Gating + "prHygiene:\n  linkedIssue: { enabled: true }\n");
        Write("title.txt", "A good enough title\n");
        Write("body.txt", "Closes #9\n");
        string[] args = ["--dry-run-pr-hygiene", "rule.yml", "--title-file", "title.txt", "--body-file", "body.txt"];
        var names = new[] { "GITHUB_REPOSITORY", "EIP_ISSUES_TOKEN" };
        var saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var name in names)
                Environment.SetEnvironmentVariable(name, null);
            var plain = new StringWriter();
            var plainExit = PolicyCommands.Run(args, plain, new StringWriter(), _cwd, _ => null);

            Environment.SetEnvironmentVariable("GITHUB_REPOSITORY", "acme-co/acme-orders-web");
            Environment.SetEnvironmentVariable("EIP_ISSUES_TOKEN", "not-a-real-token");
            var asked = new List<string>();
            var set = new StringWriter();
            var setExit = PolicyCommands.Run(args, set, new StringWriter(), _cwd, name => { asked.Add(name); return "not-a-real-token"; });

            Assert.Equal(PolicyCommands.ExitOk, plainExit);
            Assert.Equal(plainExit, setExit);
            Assert.Equal(plain.ToString(), set.ToString());
            Assert.Empty(asked);
            Assert.DoesNotContain("not-a-real-token", set.ToString());
            Assert.Contains("not run", set.ToString());
        }
        finally
        {
            for (var i = 0; i < names.Length; i++)
                Environment.SetEnvironmentVariable(names[i], saved[i]);
        }
    }

    // --- Not run: the exact rows and sentences ---
    // These pin the "Why" text of each row that a dry run rewrites and the sentences of "Not run in a dry run", so that dropping any of the special cases fails a test.

    private const string ScopeRule = Gating + "prHygiene:\n  scope: { enabled: true, requireDeclared: true }\ntemplates:\n  areas:\n    web: ['src/web/**']\n";

    private PrHygieneDryRunCommand.DryRunResult Evaluate(string rule, string body) =>
        PrHygieneDryRunCommand.Evaluate(Write("rule.yml", rule), "A good enough title", body, _cwd)!;

    private static List<(string Name, PreMergeCheckResult Result, string Why)> Rows(PrHygieneDryRunCommand.DryRunResult result) =>
        result.Checks.Checks.Select(c => (c.Name, c.Result, c.Why)).ToList();

    [Fact]
    public void TheLinkedIssueRow_SaysWhyItIsNotRun_AndNamesTheReference()
    {
        var result = Evaluate(Gating + "prHygiene:\n  linkedIssue: { enabled: true }\n", "Closes #123\n");

        Assert.Equal(
            [("Linked issue state", PreMergeCheckResult.NotRun, PrHygieneDryRunCommand.LinkedIssueNotRunWhy)],
            Rows(result));
        Assert.Equal(
            ["Linked issue state: A dry run reads no issue, because that needs the GitHub API. The title and description refer to #123."],
            result.NotRun);
    }

    [Fact]
    public void TheScopeRow_WithDeclaredAreas_IsNotRunOnFiles_AndSaysSoOnce()
    {
        var result = Evaluate(ScopeRule, "## Scope\nweb\n");

        Assert.Equal(
            [("Changes in scope", PreMergeCheckResult.NotRun, PrHygieneDryRunCommand.ScopeFilesNotRunWhy)],
            Rows(result));
        Assert.Equal(
            ["Changes in scope: A dry run has no list of changed files, because that needs git, so it could not compare them with the declared areas."],
            result.NotRun);
    }

    [Fact]
    public void TheScopeRow_WithAreasThatAnIssueMayDeclare_IsNotRun_AndSaysSoOnce()
    {
        var result = Evaluate(ScopeRule, "Closes #7\n");

        Assert.Equal(
            [("Changes in scope", PreMergeCheckResult.NotRun, PrHygieneDryRunCommand.ScopeIssueNotRunWhy)],
            Rows(result));
        Assert.Equal(
            ["Changes in scope: The areas may be declared in a linked issue, which a dry run cannot read because that needs the GitHub API."],
            result.NotRun);
    }

    [Fact]
    public void TheScopeRow_WithNoAreaAndNoIssue_FailsAsInARun_AndAddsNoNotRunSentence()
    {
        var result = Evaluate(ScopeRule, "Tidies it.\n");

        var row = Assert.Single(result.Checks.Checks);
        Assert.Equal(("Changes in scope", PreMergeCheckResult.Fail), (row.Name, row.Result));
        Assert.NotEqual(PrHygieneDryRunCommand.ScopeFilesNotRunWhy, row.Why);
        Assert.Empty(result.NotRun);
    }

    [Fact]
    public void TheDescriptionRow_KeepsItsOwnWhy_AndAddsTheTemplateSentence()
    {
        const string rule = Gating + "prHygiene:\n  description: { enabled: true, minLength: 0, template: { enabled: true } }\ntemplates:\n  pullRequest:\n    source: repo-file\n";

        var result = Evaluate(rule, "Some text.\n");

        Assert.Equal(
            [("PR description", PreMergeCheckResult.Pass, "The description is not empty. " + PrHygieneDryRunCommand.TemplateNotRunWhy)],
            Rows(result));
        Assert.Equal(
            ["PR description: The sections of the repository's own pull request template were not checked, because that file is read at the base commit with git. The other description rules ran."],
            result.NotRun);
    }

    [Fact]
    public void TheDescriptionRow_WithATemplateInTheRuleFile_IsLeftAsItIs()
    {
        const string rule = Gating + "prHygiene:\n  description: { enabled: true, minLength: 0 }\n";

        var result = Evaluate(rule, "Some text.\n");

        Assert.Equal([("PR description", PreMergeCheckResult.Pass, "The description is not empty.")], Rows(result));
        Assert.Empty(result.NotRun);
    }
}

/// <summary>Tests that set the issue token variables in the process environment run in one collection that never runs in parallel with another test.</summary>
[CollectionDefinition("IssueTokenEnvironment", DisableParallelization = true)]
public sealed class IssueTokenEnvironmentCollection
{
}
