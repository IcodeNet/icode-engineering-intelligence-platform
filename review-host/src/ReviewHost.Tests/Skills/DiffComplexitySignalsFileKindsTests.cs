using ReviewHost.Contracts;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The keyword fallback of the conditional logic, branching logic and cyclomatic complexity dimensions
/// (<see cref="ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations"/>, used when a pull request has no AST metrics) counts the
/// added lines of source files only: files that <see cref="ChangedFileClassifier.Classify"/> calls <see cref="ChangedFileKind.Source"/>. The words
/// <c>if</c>, <c>return</c> and <c>case</c> in documentation, and keys in YAML or JSON config, are not code (issue 432).
/// </summary>
public class DiffComplexitySignalsFileKindsTests
{
    // One line of prose with 2 conditionals ("if" and "&&") and 3 branches ("return", "case" and "break"), if it were read as code.
    private const string Prose = "- if the call fails && the queue is full, return the case to the owner and break the loop.";
    private const int ProseConditionals = 2;
    private const int ProseBranches = 3;
    private const int ProseLines = 4;

    // Source with 2 conditionals (if, &&) and 2 branches (return, throw).
    private static readonly string[] SourceLines = ["if (a && b) {", "  return x;", "}", "throw new Error();"];
    private const int SourceConditionals = 2;
    private const int SourceBranches = 2;

    private static IEnumerable<string> NewFile(string path, IReadOnlyCollection<string> lines) =>
        new[] { $"diff --git a/{path} b/{path}", "new file mode 100644", "--- /dev/null", $"+++ b/{path}", $"@@ -0,0 +1,{lines.Count} @@" }
            .Concat(lines.Select(l => "+" + l));

    private static string[] ProseText() => Enumerable.Repeat(Prose, ProseLines).ToArray();

    private static string Diff(params IEnumerable<string>[] files) => string.Join('\n', files.SelectMany(f => f)) + "\n";

    private static ReviewContext Context(string diff, params string[] changedFiles) =>
        new() { RepoRoot = "/tmp", ChangedFiles = changedFiles, UnifiedDiff = diff };

    [Theory]
    [InlineData("docs/competitor-review-2026-12.md")]
    [InlineData("docs/roadmap.md")]
    [InlineData("README.md")]
    [InlineData("notes/release.txt")]
    [InlineData("guide.rst")]
    public void ADocsOnlyDiff_HasNoConditionalOrBranching_AndNoContribution(string path)
    {
        var (conditional, branching, proxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(Diff(NewFile(path, ProseText())));

        Assert.Equal(0, conditional);
        Assert.Equal(0, branching);
        // The cyclomatic proxy is conditional + branching + 1: one path, no decisions, the same as an empty diff.
        Assert.Equal(1, proxy);
        Assert.Empty(contributions);
    }

    // The control for the test above: the same prose under a source name is counted, so the docs test would fail if docs were read as code.
    [Fact]
    public void TheSameProse_InASourceFile_IsCounted()
    {
        var (conditional, branching, proxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(Diff(NewFile("scripts/notes.sh", ProseText())));

        Assert.Equal(ProseConditionals * ProseLines, conditional);
        Assert.Equal(ProseBranches * ProseLines, branching);
        Assert.Equal(conditional + branching + 1, proxy);
        Assert.Equal(ProseLines, contributions.Count);
    }

    [Fact]
    public void ADocsOnlyDiff_GivesTheConditionalBranchingAndCyclomaticDimensionsNoFinding()
    {
        const string path = "docs/roadmap.md";
        // Many lines of prose, so that read as code it would pass every default threshold.
        var diff = Diff(NewFile(path, Enumerable.Repeat(Prose, 40).ToArray()));
        var context = Context(diff, path);
        // The AST cache is per thread; make sure this test reads the keyword fallback.
        ReviewHost.Skills.AstMetrics.AstMetricsCache.Reset();

        var conditional = new ConditionalLogicAnalyzer().Analyze(context);
        var branching = new BranchingLogicAnalyzer().Analyze(context);
        var cyclomatic = new CyclomaticComplexityAnalyzer().Analyze(context);

        Assert.Empty(conditional.Findings);
        Assert.Empty(branching.Findings);
        Assert.Empty(cyclomatic.Findings);
        Assert.Equal(0, conditional.RawScore);
        Assert.Equal(0, branching.RawScore);
        Assert.StartsWith("0 conditional logic addition(s) detected (proxy).", conditional.Summary);
        Assert.StartsWith("Cyclomatic complexity proxy: 1 (proxy).", cyclomatic.Summary);
    }

    [Fact]
    public void AMixedDiff_CountsOnlyTheSourceLines()
    {
        const string source = "src/orders/rules.ts";
        var diff = Diff(NewFile(source, SourceLines), NewFile("docs/design/order-retries.md", ProseText()), NewFile("CHANGELOG.md", ProseText()));

        var (conditional, branching, proxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(diff);

        Assert.Equal(SourceConditionals, conditional);
        Assert.Equal(SourceBranches, branching);
        Assert.Equal(SourceConditionals + SourceBranches + 1, proxy);
        Assert.All(contributions, c => Assert.Equal(source, c.File));
        // The if/&& line (line 1), the return (line 2) and the throw (line 4).
        Assert.Equal(new[] { 1, 2, 4 }, contributions.Select(c => c.Line));
    }

    [Theory]
    [InlineData("config/app.yaml", "if: ${{ github.event_name == 'push' && always() }}")]
    [InlineData(".github/workflows/ci.yml", "if: ${{ github.event_name == 'push' && always() }}")]
    [InlineData("settings/rules.json", "\"return\": \"case\", \"if\": \"a && b\"")]
    [InlineData("config/app.toml", "if = \"a || b\"")]
    public void YamlAndJsonConfig_FollowTheClassifier_AndAreNotCounted(string path, string line)
    {
        Assert.Equal(ChangedFileKind.Config, ChangedFileClassifier.Classify(path));

        var (conditional, branching, proxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(Diff(NewFile(path, [line, line])));

        Assert.Equal((0, 0, 1), (conditional, branching, proxy));
        Assert.Empty(contributions);
    }

    // The classifier treats any file under a docs directory as documentation, whatever its extension, so a code sample there is not counted.
    [Theory]
    [InlineData("docs/samples/retry.cs")]
    [InlineData("docs/examples/retry.ts")]
    [InlineData("site/docs/snippets/retry.py")]
    public void ACodeExtensionUnderADocsDirectory_IsDocumentationByTheClassifier_AndIsNotCounted(string path)
    {
        Assert.Equal(ChangedFileKind.Documentation, ChangedFileClassifier.Classify(path));

        var (conditional, branching, proxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(Diff(NewFile(path, SourceLines)));

        Assert.Equal((0, 0, 1), (conditional, branching, proxy));
        Assert.Empty(contributions);
    }

    // A source file after a docs file in the same diff is counted again: the skip is per file.
    [Fact]
    public void ASourceFileAfterADocsFile_IsCountedAgain()
    {
        var diff = Diff(NewFile("README.md", ProseText()), NewFile("src/a.cs", SourceLines));

        var (conditional, branching, _, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(diff);

        Assert.Equal((SourceConditionals, SourceBranches), (conditional, branching));
        Assert.All(contributions, c => Assert.Equal("src/a.cs", c.File));
    }

    // ComponentComplexity adds the diff signals only when a component file is touched; docs lines no longer raise that score either.
    [Fact]
    public void ComponentComplexity_IgnoresDocsLines()
    {
        var withDocs = Diff(NewFile("src/components/Button.tsx", SourceLines), NewFile("docs/button.md", ProseText()));
        var sourceOnly = Diff(NewFile("src/components/Button.tsx", SourceLines));

        var a = new ComponentComplexityAnalyzer().Analyze(Context(withDocs, "src/components/Button.tsx", "docs/button.md"));
        var b = new ComponentComplexityAnalyzer().Analyze(Context(sourceOnly, "src/components/Button.tsx"));

        Assert.Equal(b.RawScore, a.RawScore);
        Assert.Equal(b.Summary, a.Summary);
    }
}
