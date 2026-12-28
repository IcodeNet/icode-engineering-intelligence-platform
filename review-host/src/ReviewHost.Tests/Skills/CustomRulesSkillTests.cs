using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class CustomRulesSkillTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try
            {
                if (Directory.Exists(p))
                    Directory.Delete(p, true);
                else
                    File.Delete(p);
            }
            catch { }
        }
    }

    private string WritePolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-custom-skill-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    private string MakeRepo(params (string Path, string Content)[] files)
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-custom-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _tempPaths.Add(root);
        foreach (var (relative, content) in files)
        {
            var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        return root;
    }

    private const string ConsoleRule = """
        customRules:
          rules:
            - id: no-console-log
              pattern: 'console\.log\('
        """;

    private static string Rule(string id, string pattern, string extra = "") =>
        $"customRules:\n  rules:\n    - id: '{id}'\n      pattern: '{pattern}'\n{extra}";

    private static string Diff(params string[] lines) => string.Join("\n", lines) + "\n";

    private IReadOnlyList<Finding> Run(string policyYaml, string? diff, string[] changed, string? repoRoot = null, SafeReadSkips? skips = null) =>
        new CustomRulesSkill().Evaluate(new ReviewContext
        {
            RepoRoot = repoRoot ?? MakeRepo(),
            PolicyPath = WritePolicy(policyYaml),
            UnifiedDiff = diff,
            ChangedFiles = changed,
            ReadSkips = skips ?? new SafeReadSkips()
        });

    [Fact]
    public void NoPolicyPath_IsNotApplicable()
    {
        var skill = new CustomRulesSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = null };
        Assert.False(skill.IsApplicable(ctx));
        Assert.Empty(skill.Evaluate(ctx));
    }

    [Fact]
    public void NoSection_OrDisabled_ReportsNothing()
    {
        var diff = Diff("+++ b/src/a.ts", "@@ -0,0 +1,1 @@", "+console.log(1);");
        Assert.Empty(Run("gate:\n  failThreshold: Major\n", diff, ["src/a.ts"]));
        Assert.Empty(Run("customRules:\n  enabled: false\n  rules:\n    - id: x\n      pattern: 'console'\n", diff, ["src/a.ts"]));
    }

    [Fact]
    public void AddedLine_ReportsTheTrueLineInTheNewFile_AcrossHunks()
    {
        var diff = Diff(
            "diff --git a/src/app.ts b/src/app.ts",
            "index 1111111..2222222 100644",
            "--- a/src/app.ts",
            "+++ b/src/app.ts",
            "@@ -1,3 +1,4 @@",
            " line one",
            "+console.log('a');",
            " line two",
            " line three",
            "@@ -10,2 +11,3 @@ function tail() {",
            " ten",
            "-removed",
            "+console.log('b');",
            "+plain");

        var findings = Run(ConsoleRule, diff, ["src/app.ts"]);

        Assert.Equal(new[] { 2, 12 }, findings.Select(f => f.Line!.Value).OrderBy(l => l).ToArray());
        Assert.All(findings, f => Assert.Equal("src/app.ts", f.File));
    }

    [Fact]
    public void FindingFields_FollowTheRule()
    {
        var policy = Rule("no-eval", "eval\\(", "      severity: Blocker\n      message: 'eval is banned.'\n      suggestion: 'Parse the input instead.'\n");
        var diff = Diff("+++ b/src/a.js", "@@ -0,0 +1,1 @@", "+eval(input);");

        var f = Assert.Single(Run(policy, diff, ["src/a.js"]));

        Assert.Equal("Custom-no-eval", f.Id);
        Assert.Equal("Custom-no-eval", f.Rule);
        Assert.Equal(Severity.Blocker, f.Severity);
        Assert.Equal("eval is banned.", f.Message);
        Assert.Equal("Parse the input instead.", f.Suggestion);
        Assert.Equal("CustomRule", f.Category);
        Assert.Equal(1, f.Line);
    }

    [Fact]
    public void Defaults_AreMinorWithAGeneratedMessage()
    {
        var diff = Diff("+++ b/src/a.ts", "@@ -0,0 +1,1 @@", "+console.log(1);");
        var f = Assert.Single(Run(ConsoleRule, diff, ["src/a.ts"]));
        Assert.Equal(Severity.Minor, f.Severity);
        Assert.Equal("Custom rule 'no-console-log' matched.", f.Message);
        Assert.Null(f.Suggestion);
    }

    [Fact]
    public void DeletedLines_AndDeletedFiles_AreNotScanned()
    {
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,2 +1,1 @@",
            "-console.log('old');",
            " kept",
            "diff --git a/src/gone.ts b/src/gone.ts",
            "deleted file mode 100644",
            "--- a/src/gone.ts",
            "+++ /dev/null",
            "@@ -1,1 +0,0 @@",
            "-console.log('gone');");

        Assert.Empty(Run(ConsoleRule, diff, ["src/a.ts", "src/gone.ts"]));
    }

    [Fact]
    public void AddedLineThatLooksLikeAFileHeader_IsStillScanned()
    {
        var diff = Diff("+++ b/notes.txt", "@@ -0,0 +1,1 @@", "+++ console.log('x');");
        var f = Assert.Single(Run(ConsoleRule, diff, ["notes.txt"]));
        Assert.Equal(1, f.Line);
    }

    [Fact]
    public void CrLfDiff_AndCrLfLines_MatchLineEndAnchors()
    {
        var policy = Rule("ends-with-semicolon-call", "log\\(\\d\\);$");
        var diff = "+++ b/src/a.ts\r\n@@ -0,0 +1,2 @@\r\n+log(1);\r\n+log(2)\r\n";
        var f = Assert.Single(Run(policy, diff, ["src/a.ts"]));
        Assert.Equal(1, f.Line);
    }

    [Fact]
    public void AddedLinesOnlyTrue_IgnoresAMatchThatAlreadyExisted()
    {
        var repo = MakeRepo(("src/a.ts", "console.log('old');\nconst a = 1;\nconsole.log('new');\n"));
        var diff = Diff("+++ b/src/a.ts", "@@ -1,2 +1,3 @@", " console.log('old');", " const a = 1;", "+console.log('new');");

        var f = Assert.Single(Run(ConsoleRule, diff, ["src/a.ts"], repo));

        Assert.Equal(3, f.Line);
    }

    [Fact]
    public void AddedLinesOnlyFalse_ScansTheWholeChangedFile()
    {
        var repo = MakeRepo(("src/a.ts", "console.log('old');\nconst a = 1;\nconsole.log('new');\n"));
        var diff = Diff("+++ b/src/a.ts", "@@ -1,2 +1,3 @@", " console.log('old');", " const a = 1;", "+console.log('new');");
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");

        var findings = Run(policy, diff, ["src/a.ts"], repo);

        Assert.Equal(new[] { 1, 3 }, findings.Select(f => f.Line!.Value).OrderBy(l => l).ToArray());
    }

    [Fact]
    public void WholeFileScan_ReportsTrueLinesWithCrLfAndNoTrailingBlankLine()
    {
        var repo = MakeRepo(("src/a.ts", "const a = 1;\r\nconsole.log(a);\r\n"));
        var policy = Rule("no-console-log", "console\\.log\\(.*;$", "      addedLinesOnly: false\n");
        var f = Assert.Single(Run(policy, null, ["src/a.ts"], repo));
        Assert.Equal(2, f.Line);
    }

    [Fact]
    public void WithoutADiff_AnAddedLinesRuleScansTheChangedFile()
    {
        var repo = MakeRepo(("src/a.ts", "ok\nconsole.log(1);\n"));
        var f = Assert.Single(Run(ConsoleRule, null, ["src/a.ts"], repo));
        Assert.Equal(2, f.Line);
    }

    [Fact]
    public void ChangedFileList_LimitsTheFilesScanned()
    {
        var diff = Diff(
            "+++ b/src/a.ts", "@@ -0,0 +1,1 @@", "+console.log(1);",
            "+++ b/src/skipped.ts", "@@ -0,0 +1,1 @@", "+console.log(2);");
        var f = Assert.Single(Run(ConsoleRule, diff, ["src/a.ts"]));
        Assert.Equal("src/a.ts", f.File);
    }

    [Fact]
    public void IncludeAndExclude_ScopeTheRule()
    {
        var policy = Rule("no-console-log", "console\\.log\\(", "      include: ['src/**']\n      exclude: ['**/*.test.ts']\n");
        var diff = Diff(
            "+++ b/src/a.ts", "@@ -0,0 +1,1 @@", "+console.log(1);",
            "+++ b/src/a.test.ts", "@@ -0,0 +1,1 @@", "+console.log(2);",
            "+++ b/scripts/seed.ts", "@@ -0,0 +1,1 @@", "+console.log(3);");

        var f = Assert.Single(Run(policy, diff, ["src/a.ts", "src/a.test.ts", "scripts/seed.ts"]));

        Assert.Equal("src/a.ts", f.File);
    }

    [Fact]
    public void BadRegex_IsAConfigFinding_NotACrash_AndOtherRulesStillRun()
    {
        var policy = "customRules:\n  rules:\n    - id: broken\n      pattern: '(unclosed'\n    - id: no-console-log\n      pattern: 'console\\.log\\('\n";
        var diff = Diff("+++ b/src/a.ts", "@@ -0,0 +1,1 @@", "+console.log(1);");

        var findings = Run(policy, diff, ["src/a.ts"]);

        var config = Assert.Single(findings, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Equal(Severity.Info, config.Severity);
        Assert.Equal("Configuration", config.Category);
        Assert.Contains("id 'broken'", config.Message);
        Assert.Single(findings, f => f.Rule == "Custom-no-console-log");
        Assert.Equal(2, findings.Count);
    }

    [Fact]
    public void SlowPattern_TimesOutOnce_AsAConfigFinding_AndTheRuleStops()
    {
        // A pattern with nested quantifiers backtracks exponentially on this line, so the 250 ms match timeout fires.
        // The lookahead keeps the pattern on the backtracking engine, which is the one that can time out.
        var policy = Rule("slow", "^(?=a)(([a-z])+.)+[A-Z]([a-z])+$");
        var slowLine = new string('a', 40) + ".";
        var diff = Diff(
            "+++ b/src/a.ts", "@@ -0,0 +1,1 @@", "+" + slowLine,
            "+++ b/src/b.ts", "@@ -0,0 +1,1 @@", "+" + slowLine);

        var findings = Run(policy, diff, ["src/a.ts", "src/b.ts"]);

        var f = Assert.Single(findings);
        Assert.Equal(GateLogic.ConfigurationRule, f.Rule);
        Assert.Equal(Severity.Info, f.Severity);
        Assert.Contains("'slow'", f.Message);
        Assert.Contains("took longer than 250 ms", f.Message);
    }

    [Fact]
    public void MatchesPerFile_AreCapped_WithOneNote()
    {
        var lines = Enumerable.Range(0, 25).Select(_ => "+console.log(1);").ToArray();
        var diff = Diff(["+++ b/src/a.ts", "@@ -0,0 +1,25 @@", .. lines]);

        var findings = Run(ConsoleRule, diff, ["src/a.ts"]);

        Assert.Equal(CustomRuleLimits.MaxMatchesPerRulePerFile, findings.Count(f => f.Rule == "Custom-no-console-log"));
        Assert.Contains("more than 20 matches in one file", Assert.Single(findings, f => f.Rule == GateLogic.ConfigurationRule).Message);
    }

    [Fact]
    public void LinesPastTheLineCap_AreNotScanned()
    {
        var content = string.Concat(Enumerable.Repeat("x\n", CustomRuleLimits.MaxLinesPerFile)) + "console.log(1);\n";
        var repo = MakeRepo(("src/big.ts", content));
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");

        var findings = Run(policy, null, ["src/big.ts"], repo);

        var f = Assert.Single(findings);
        Assert.Equal(GateLogic.ConfigurationRule, f.Rule);
        Assert.Contains("only the first 20000 are scanned", f.Message);
    }

    private (IReadOnlyList<Finding> Findings, IReadOnlyList<AnalysisLimit> Limits) RunForLimits(string policyYaml, string? diff, string[] changed, string? repoRoot = null)
    {
        var context = new ReviewContext
        {
            RepoRoot = repoRoot ?? MakeRepo(),
            PolicyPath = WritePolicy(policyYaml),
            UnifiedDiff = diff,
            ChangedFiles = changed
        };
        var findings = new CustomRulesSkill().Evaluate(context);
        return (findings, context.Limits.Snapshot());
    }

    [Fact]
    public void TheMatchCapPerFile_IsRecordedAsALimit()
    {
        var lines = Enumerable.Range(0, 25).Select(_ => "+console.log(1);").ToArray();
        var diff = Diff(["+++ b/src/a.ts", "@@ -0,0 +1,25 @@", .. lines]);

        var (_, limits) = RunForLimits(ConsoleRule, diff, ["src/a.ts"]);

        var limit = Assert.Single(limits);
        Assert.Equal("CustomRules", limit.Area);
        Assert.Equal("cap", limit.Kind);
        Assert.Contains("'no-console-log'", limit.Detail);
        Assert.Contains("more than 20 matches in one file", limit.Detail);
    }

    [Fact]
    public void TheLineCapPerFile_IsRecordedAsALimit()
    {
        var content = string.Concat(Enumerable.Repeat("x\n", CustomRuleLimits.MaxLinesPerFile)) + "console.log(1);\n";
        var repo = MakeRepo(("src/big.ts", content));
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");

        var (_, limits) = RunForLimits(policy, null, ["src/big.ts"], repo);

        var limit = Assert.Single(limits);
        Assert.Equal("cap", limit.Kind);
        Assert.Contains("only the first 20000 are scanned", limit.Detail);
    }

    [Fact]
    public void LinesLongerThanTheMatchedLength_AreRecordedOnce_WhateverTheNumberOfRules()
    {
        var longLine = "var x = '" + new string('a', CustomRuleLimits.MaxLineLength + 100) + "';";
        var repo = MakeRepo(("src/app.ts", longLine + "\nshort\n" + longLine + "\n"));
        var policy = "customRules:\n  rules:\n    - id: first\n      pattern: 'zzz'\n      addedLinesOnly: false\n    - id: second\n      pattern: 'yyy'\n      addedLinesOnly: false\n";

        var (_, limits) = RunForLimits(policy, null, ["src/app.ts"], repo);

        var limit = Assert.Single(limits);
        Assert.Equal("truncated", limit.Kind);
        Assert.Equal(2, limit.Count);
        Assert.Contains("2 line(s) are longer than 2000 characters", limit.Detail);
    }

    [Fact]
    public void RulesThatStayWithinTheirCaps_RecordNothing()
    {
        var diff = Diff("+++ b/src/a.ts", "@@ -0,0 +1,1 @@", "+console.log(1);");

        var (findings, limits) = RunForLimits(ConsoleRule, diff, ["src/a.ts"]);

        Assert.Single(findings);
        Assert.Empty(limits);
    }

    [Fact]
    public void ChangedFileOutsideTheRepository_IsNotRead()
    {
        var parent = MakeRepo(("outside.ts", "console.log(1);\n"));
        var repo = Path.Combine(parent, "repo");
        Directory.CreateDirectory(repo);
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");

        Assert.Empty(Run(policy, null, ["../outside.ts"], repo));
    }

    [Fact]
    public void MissingFile_IsSkipped()
    {
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");
        Assert.Empty(Run(policy, null, ["src/deleted.ts"]));
    }

    [Fact]
    public void PluginWrapper_ReturnsTheSkillFindings_UnderTheSkillName()
    {
        var plugin = new ReviewHost.Plugins.CustomRulesPlugin();
        Assert.Equal("CustomRules", plugin.Name);
        var diff = Diff("+++ b/src/a.ts", "@@ -0,0 +1,1 @@", "+console.log(1);");
        var findings = plugin.Run(new ReviewContext
        {
            RepoRoot = MakeRepo(),
            PolicyPath = WritePolicy(ConsoleRule),
            UnifiedDiff = diff,
            ChangedFiles = ["src/a.ts"]
        });
        Assert.Single(findings);
    }

    private IReadOnlyList<Finding> RunWith(CustomRulesSkill skill, string policyYaml, string diff, string[] changed, string? repoRoot = null) =>
        skill.Evaluate(new ReviewContext
        {
            RepoRoot = repoRoot ?? MakeRepo(),
            PolicyPath = WritePolicy(policyYaml),
            UnifiedDiff = diff,
            ChangedFiles = changed
        });

    private static Func<TimeSpan> StepClock(TimeSpan step)
    {
        var now = TimeSpan.Zero;
        return () => now += step;
    }

    private static string Added(string file, IEnumerable<string> lines)
    {
        var list = lines.ToList();
        return Diff(new[] { $"+++ b/{file}", $"@@ -0,0 +1,{list.Count} @@" }.Concat(list.Select(l => "+" + l)).ToArray());
    }

    [Fact]
    public void RuleBudget_SkipsASlowRuleForTheRestOfTheRun_WithOneNote()
    {
        var skill = new CustomRulesSkill(
            new CustomRuleBudget(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1)), StepClock(TimeSpan.FromSeconds(1)), () => null);
        var quiet = Enumerable.Repeat("plain", 1000);
        var diff = Added("src/a.ts", quiet) + Added("src/b.ts", new[] { "needle" });

        var findings = RunWith(skill, Rule("needle", "needle"), diff, ["src/a.ts", "src/b.ts"]);

        var f = Assert.Single(findings);
        Assert.Equal(GateLogic.ConfigurationRule, f.Rule);
        Assert.Equal(Severity.Info, f.Severity);
        Assert.Contains("'needle'", f.Message);
        Assert.Contains("used more than 1 s", f.Message);
    }

    [Fact]
    public void RunBudget_SkipsTheRemainingRules_WithOneNote()
    {
        var skill = new CustomRulesSkill(
            new CustomRuleBudget(TimeSpan.FromHours(1), TimeSpan.FromSeconds(2)), StepClock(TimeSpan.FromSeconds(1)), () => null);
        var policy = "customRules:\n  rules:\n    - id: first\n      pattern: 'zzz'\n    - id: second\n      pattern: 'needle'\n";

        var findings = RunWith(skill, policy, Added("src/a.ts", new[] { "needle" }), ["src/a.ts"]);

        var f = Assert.Single(findings);
        Assert.Equal(GateLogic.ConfigurationRule, f.Rule);
        Assert.Contains("in total; the remaining rules are skipped", f.Message);
    }

    [Fact]
    public void DefaultBudgets_DoNotStopAnOrdinaryRun()
    {
        var skill = new CustomRulesSkill(null, null, () => "base");
        var findings = RunWith(skill, ConsoleRule, Added("src/a.ts", new[] { "console.log(1);" }), ["src/a.ts"]);
        Assert.Equal("Custom-no-console-log", Assert.Single(findings).Rule);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("head-fallback")]
    public void HeadPolicy_UsesTheStricterBudget_AndSaysSo(string source)
    {
        var skill = new CustomRulesSkill(null, null, () => source);
        var findings = RunWith(skill, ConsoleRule, Added("src/a.ts", new[] { "console.log(1);" }), ["src/a.ts"]);

        var note = Assert.Single(findings, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Contains($"policy source '{source}'", note.Message);
        Assert.Contains("1 s per rule and 10 s in total", note.Message);
        Assert.Single(findings, f => f.Rule == "Custom-no-console-log");
    }

    [Fact]
    public void BasePolicy_HasNoHeadNote()
    {
        var skill = new CustomRulesSkill(null, null, () => "base");
        var findings = RunWith(skill, ConsoleRule, Added("src/a.ts", new[] { "console.log(1);" }), ["src/a.ts"]);
        Assert.DoesNotContain(findings, f => f.Rule == GateLogic.ConfigurationRule);
    }

    [Fact]
    public void Budget_BacktrackingPattern_IsCheckedOnEveryLine_SoTheOvershootIsBounded()
    {
        // A lookahead keeps the pattern on the backtracking engine. Each clock read advances 0.3 s, so the 1 s rule budget
        // is spent after a few lines, long before the needle on line 50.
        var skill = new CustomRulesSkill(
            new CustomRuleBudget(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1)), StepClock(TimeSpan.FromMilliseconds(300)), () => null);
        var lines = Enumerable.Repeat("plain", 49).Append("needle").Concat(Enumerable.Repeat("plain", 500));

        var findings = RunWith(skill, Rule("needle", "(?=needle)needle"), Added("src/a.ts", lines), ["src/a.ts"]);

        var f = Assert.Single(findings);
        Assert.Equal(GateLogic.ConfigurationRule, f.Rule);
        Assert.Contains("used more than 1 s", f.Message);
    }

    [Fact]
    public void Budget_LinearTimePattern_IsCheckedEveryInterval()
    {
        var skill = new CustomRulesSkill(
            new CustomRuleBudget(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1)), StepClock(TimeSpan.FromMilliseconds(300)), () => null);
        var lines = Enumerable.Repeat("plain", 49).Append("needle").Concat(Enumerable.Repeat("plain", 400));

        var findings = RunWith(skill, Rule("needle", "needle"), Added("src/a.ts", lines), ["src/a.ts"]);

        var f = Assert.Single(findings);
        Assert.Equal("Custom-needle", f.Rule);
        Assert.Equal(50, f.Line);
    }

    [SymlinkFact]
    public void WholeFile_ManyUnsafeFiles_AreCountedInTheSharedSkips()
    {
        var repo = MakeRepo(("src/real.ts", "console.log(1);\n"));
        File.CreateSymbolicLink(Path.Combine(repo, "src", "a.ts"), Path.Combine(repo, "src", "real.ts"));
        File.CreateSymbolicLink(Path.Combine(repo, "src", "b.ts"), Path.Combine(repo, "src", "real.ts"));
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");

        var skips = new SafeReadSkips();

        Assert.Empty(Run(policy, null, ["src/a.ts", "src/b.ts"], repo, skips));

        Assert.Equal(2, skips.SymbolicLinks);
        Assert.Contains("2 changed file(s) were not read", skips.ToNote("x"));
    }

    [SymlinkFact]
    public void WholeFile_SymlinkedFile_IsNotRead()
    {
        var repo = MakeRepo(("src/real.ts", "console.log(1);\n"));
        File.CreateSymbolicLink(Path.Combine(repo, "src", "link.ts"), Path.Combine(repo, "src", "real.ts"));
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");

        var skips = new SafeReadSkips();

        Assert.Empty(Run(policy, null, ["src/link.ts"], repo, skips));

        Assert.Equal(1, skips.SymbolicLinks);
    }

    [SymlinkFact]
    public void WholeFile_FileUnderASymlinkedDirectory_IsNotRead()
    {
        var outside = MakeRepo(("secret.ts", "console.log(1);\n"));
        var repo = MakeRepo();
        Directory.CreateSymbolicLink(Path.Combine(repo, "docs"), outside);
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");

        var skips = new SafeReadSkips();

        Assert.Empty(Run(policy, null, ["docs/secret.ts"], repo, skips));

        Assert.Equal(1, skips.SymbolicLinks);
    }

    [Fact]
    public void WholeFile_OversizeFile_IsSkippedAndCounted()
    {
        var repo = MakeRepo(("src/big.ts", new string('x', (int)CustomRuleLimits.MaxFileBytes + 10) + "\nconsole.log(1);\n"));
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");

        var skips = new SafeReadSkips();

        Assert.Empty(Run(policy, null, ["src/big.ts"], repo, skips));

        Assert.Equal(1, skips.TooLarge);
    }

    [Fact]
    public void WholeFile_VeryLongLine_IsCutAndLaterLinesKeepTheirNumbers()
    {
        var repo = MakeRepo(("src/long.ts", new string('a', 500_000) + "\nconsole.log(1);\n"));
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");

        var f = Assert.Single(Run(policy, null, ["src/long.ts"], repo));

        Assert.Equal("Custom-no-console-log", f.Rule);
        Assert.Equal(2, f.Line);
    }

    [Fact]
    public void WholeFile_Directory_GivesNoLines()
    {
        var repo = MakeRepo(("src/sub/a.ts", "console.log(1);\n"));
        var policy = Rule("no-console-log", "console\\.log\\(", "      addedLinesOnly: false\n");
        Assert.Empty(Run(policy, null, ["src/sub"], repo));
    }


    private const string VarPattern = @"^(\s*)var\s+(\w+)";
    private const string VarReplacement = "      replacement: '${1}let $2'\n";

    private static string VarDiff(params string[] added) =>
        Diff(new[] { "+++ b/src/app.ts", $"@@ -0,0 +1,{added.Length} @@" }.Concat(added.Select(a => "+" + a)).ToArray());

    [Fact]
    public void Replacement_GivesTheFindingAFixForTheAddedLine_KeepingTheIndentation()
    {
        var diff = Diff(
            "diff --git a/src/app.ts b/src/app.ts",
            "--- a/src/app.ts",
            "+++ b/src/app.ts",
            "@@ -1,2 +1,4 @@",
            " one",
            " two",
            "+function f() {",
            "+  var total = 0;");

        var finding = Assert.Single(Run(Rule("no-var", VarPattern, VarReplacement), diff, ["src/app.ts"]));

        Assert.Equal(4, finding.Line);
        var fix = Assert.IsType<FindingFix>(finding.Fix);
        Assert.Equal(4, fix.StartLine);
        Assert.Equal(4, fix.EndLine);
        Assert.Equal("  let total = 0;", fix.ReplacementText);
    }

    [Fact]
    public void Fix_OnTheLastLineOfAFileWithoutAFinalNewline_RecordsTheLengthOfTheLine()
    {
        var diff = Diff("+++ b/src/app.ts", "@@ -0,0 +1,2 @@", "+one", "+  var total = 0;", "\\ No newline at end of file");

        var finding = Assert.Single(Run(Rule("no-var", VarPattern, VarReplacement), diff, ["src/app.ts"]));

        Assert.Equal(2, finding.Fix!.StartLine);
        Assert.Equal("  let total = 0;", finding.Fix.ReplacementText);
        Assert.Equal("  var total = 0;".Length, finding.Fix.FinalLineLength);
    }

    [Fact]
    public void Fix_OnALineBeforeTheLastLineOfAFileWithoutAFinalNewline_HasNoFinalLineLength()
    {
        var diff = Diff("+++ b/src/app.ts", "@@ -0,0 +1,2 @@", "+var total = 0;", "+done", "\\ No newline at end of file");

        var finding = Assert.Single(Run(Rule("no-var", VarPattern, VarReplacement), diff, ["src/app.ts"]));

        Assert.Null(finding.Fix!.FinalLineLength);
    }

    [Fact]
    public void Replacement_AppliesToEveryMatchInTheLine()
    {
        var finding = Assert.Single(Run(Rule("no-console", @"console\.log\(", "      replacement: 'logger.info('\n"), VarDiff("console.log(a); console.log(b);"), ["src/app.ts"]));

        Assert.Equal("logger.info(a); logger.info(b);", finding.Fix!.ReplacementText);
    }

    [Fact]
    public void Fix_Description_IsTheRuleSuggestion_OrNamesTheRule()
    {
        var withSuggestion = Assert.Single(Run(Rule("no-var", VarPattern, VarReplacement + "      suggestion: 'Declare with let.'\n"), VarDiff("var a = 1;"), ["src/app.ts"]));
        Assert.Equal("Declare with let.", withSuggestion.Fix!.Description);

        var without = Assert.Single(Run(Rule("no-var", VarPattern, VarReplacement), VarDiff("var a = 1;"), ["src/app.ts"]));
        Assert.Equal("Apply the replacement of rule 'no-var'.", without.Fix!.Description);
    }

    [Fact]
    public void RuleWithoutReplacement_HasNoFix()
    {
        var finding = Assert.Single(Run(Rule("no-var", VarPattern), VarDiff("var a = 1;"), ["src/app.ts"]));

        Assert.Null(finding.Fix);
    }

    [Fact]
    public void EmptyReplacement_RemovesTheLine()
    {
        var finding = Assert.Single(Run(Rule("no-debugger", @"^\s*debugger;\s*$", "      replacement: ''\n"), VarDiff("  debugger;"), ["src/app.ts"]));

        Assert.Equal("", finding.Fix!.ReplacementText);
        Assert.Equal(1, finding.Fix.StartLine);
    }

    [Fact]
    public void ReplacementThatChangesNothing_HasNoFix()
    {
        var finding = Assert.Single(Run(Rule("same", "console", "      replacement: 'console'\n"), VarDiff("console.log(1);"), ["src/app.ts"]));

        Assert.Null(finding.Fix);
    }

    [Fact]
    public void FixThatExceedsTheLineCap_IsNotReported_ButTheFindingIs()
    {
        var policy = Rule("explode", "x", "      replacement: \"a\\nb\\nc\\nd\\ne\\nf\"\n");

        var findings = Run(policy, VarDiff("x", "xx"), ["src/app.ts"]);

        Assert.Equal(2, findings.Count);
        var single = findings.Single(f => f.Line == 1);
        Assert.Equal("a\nb\nc\nd\ne\nf", single.Fix!.ReplacementText);
        var doubled = findings.Single(f => f.Line == 2);
        Assert.Null(doubled.Fix);
    }

    [Fact]
    public void FixThatExceedsTheLengthCap_IsNotReported()
    {
        var policy = Rule("grow", "a", $"      replacement: '{new string('b', 400)}'\n");

        var finding = Assert.Single(Run(policy, VarDiff(new string('a', 12)), ["src/app.ts"]));

        Assert.Null(finding.Fix);
    }

    [Fact]
    public void LineLongerThanTheMatchedLength_HasNoFix()
    {
        var longLine = "var x = '" + new string('a', CustomRuleLimits.MaxLineLength + 100) + "';";

        var finding = Assert.Single(Run(Rule("no-var", VarPattern, VarReplacement), VarDiff(longLine), ["src/app.ts"]));

        Assert.Equal(1, finding.Line);
        Assert.Null(finding.Fix);
    }

    [Fact]
    public void WholeFileRule_FixesOnlyLinesThatTheDiffAdds()
    {
        var repo = MakeRepo(("src/app.ts", "var old = 1;\ncontext line\nvar added = 2;\n"));
        var diff = Diff(
            "diff --git a/src/app.ts b/src/app.ts",
            "--- a/src/app.ts",
            "+++ b/src/app.ts",
            "@@ -1,2 +1,3 @@",
            " var old = 1;",
            " context line",
            "+var added = 2;");
        var policy = Rule("no-var", VarPattern, VarReplacement + "      addedLinesOnly: false\n");

        var findings = Run(policy, diff, ["src/app.ts"], repo).OrderBy(f => f.Line).ToList();

        Assert.Equal(new[] { 1, 3 }, findings.Select(f => f.Line!.Value).ToArray());
        Assert.Null(findings[0].Fix);
        Assert.Equal("let added = 2;", findings[1].Fix!.ReplacementText);
        Assert.Equal(3, findings[1].Fix!.StartLine);
    }

    [Fact]
    public void WholeFileRule_LineThatDiffersFromTheDiffText_HasNoFix()
    {
        // The workspace holds the merge of the pull request, so a line can read differently from the pull request head that the diff describes.
        var repo = MakeRepo(("src/app.ts", "var changed = 3;\n"));
        var policy = Rule("no-var", VarPattern, VarReplacement + "      addedLinesOnly: false\n");

        var finding = Assert.Single(Run(policy, VarDiff("var added = 2;"), ["src/app.ts"], repo));

        Assert.Equal(1, finding.Line);
        Assert.Null(finding.Fix);
    }

    [Fact]
    public void WholeFileRule_WithoutADiff_HasNoFix()
    {
        var repo = MakeRepo(("src/app.ts", "var a = 1;\n"));
        var policy = Rule("no-var", VarPattern, VarReplacement + "      addedLinesOnly: false\n");

        var finding = Assert.Single(Run(policy, null, ["src/app.ts"], repo));

        Assert.Null(finding.Fix);
    }

    [Fact]
    public void FixLinesAreNumberedInTheNewFile_AcrossHunks()
    {
        var diff = Diff(
            "diff --git a/src/app.ts b/src/app.ts",
            "--- a/src/app.ts",
            "+++ b/src/app.ts",
            "@@ -1,3 +1,4 @@",
            " one",
            "+var first = 1;",
            " two",
            " three",
            "@@ -10,2 +11,3 @@ function tail() {",
            " ten",
            "-removed",
            "+var second = 2;",
            "+plain");

        var findings = Run(Rule("no-var", VarPattern, VarReplacement), diff, ["src/app.ts"]).OrderBy(f => f.Line).ToList();

        Assert.Equal(new[] { 2, 12 }, findings.Select(f => f.Fix!.StartLine).ToArray());
        Assert.Equal(new[] { "let first = 1;", "let second = 2;" }, findings.Select(f => f.Fix!.ReplacementText).ToArray());
    }

    // A backslash is part of a name from git: src\x.ts is not excluded by src/** and its added lines are never taken for those of src/x.ts.
    [Fact]
    public void ABackslashName_IsItsOwnFile_ForScopeAndAddedLines()
    {
        var diff = Diff(
            "diff --git \"a/src\\\\x.ts\" \"b/src\\\\x.ts\"", "new file mode 100644", "--- /dev/null", "+++ \"b/src\\\\x.ts\"", "@@ -0,0 +1 @@", "+console.log('backslash');",
            "diff --git a/src/x.ts b/src/x.ts", "--- a/src/x.ts", "+++ b/src/x.ts", "@@ -1 +1,2 @@", " keep", "+const clean = 1;");

        var findings = Run(Rule("no-console", "console\\.log", "      exclude: ['src/**']\n"), diff, ["src\\x.ts", "src/x.ts"]);

        var f = Assert.Single(findings);
        Assert.Equal("src\\x.ts", f.File);
        Assert.Equal(1, f.Line);
    }

    /// <summary>The v2 fingerprint as it was before unnamed-function positions were normalised: the message with numbers, hashes and GUIDs
    /// replaced and whitespace collapsed, and nothing else, then the rule, the file and the occurrence index.</summary>
    private static string V2BeforePositionNormalising(Finding f, int occurrence)
    {
        static string Hex(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        var text = System.Text.RegularExpressions.Regex.Replace(FingerprintHelper.StabilizeMessage(f.Message, 400), @"\s+", " ").Trim();
        text = text.Length > 200 ? text[..200] : text;
        return Hex($"v2:{f.Rule}:{f.File}:{Hex(text)}:{occurrence}")[..32];
    }

    [Fact]
    public void AMessageHoldingTheNameOfAnUnnamedFunction_KeepsItsV2Fingerprint_AndItsOrder()
    {
        // The policy text is copied into the message unchanged. Only the unnamed-function check normalises <anonymous>@L12:C17, so a dismissal
        // recorded for this custom-rule finding keeps matching.
        var policy = Rule("no-anon", "anon\\(", "      message: 'Do not call anon() here; see `<anonymous>@L12:C17` in the notes.'\n");
        var diff = Diff("+++ b/src/a.ts", "@@ -0,0 +1,2 @@", "+anon(1);", "+anon(2);");

        var findings = FingerprintHelper.PopulateFingerprintsV2(Run(policy, diff, ["src/a.ts"]).OrderByDescending(f => f.Line).ToList());

        Assert.Equal(2, findings.Count);
        Assert.Contains("`<anonymous>@L12:C17`", findings[0].Message);
        Assert.Equal(new[] { 2, 1 }, findings.Select(f => f.Line!.Value));
        Assert.Equal(V2BeforePositionNormalising(findings[1], 0), findings[1].FingerprintV2);
        Assert.Equal(V2BeforePositionNormalising(findings[0], 1), findings[0].FingerprintV2);
    }
}
