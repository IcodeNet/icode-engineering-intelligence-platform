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

    private IReadOnlyList<Finding> Run(string policyYaml, string? diff, string[] changed, string? repoRoot = null) =>
        new CustomRulesSkill().Evaluate(new ReviewContext
        {
            RepoRoot = repoRoot ?? MakeRepo(),
            PolicyPath = WritePolicy(policyYaml),
            UnifiedDiff = diff,
            ChangedFiles = changed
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
        var policy = Rule("slow", "^(([a-z])+.)+[A-Z]([a-z])+$");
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
}
