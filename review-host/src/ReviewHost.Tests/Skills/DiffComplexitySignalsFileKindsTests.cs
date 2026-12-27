using ReviewHost.Contracts;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The keyword fallback of the conditional logic, branching logic and cyclomatic complexity dimensions
/// (<see cref="ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations"/>, used when a pull request has no AST metrics) counts the
/// added lines of the files that the cognitive complexity proxy reads: those that <see cref="ChangedFileClassifier.IsSkippedForChurn"/> keeps. The words
/// <c>if</c>, <c>return</c> and <c>case</c> in documentation, and keys in YAML or JSON config, are not code (issue 432); the <c>if:</c> keys and
/// <c>run:</c> scripts of a CI workflow, and a dependency manifest, are (issue 439). The nesting depth proxy skips the same files.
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

    // A CI workflow is config to the classifier but is kept by IsSkippedForChurn, so it is counted (see the workflow tests below, issue 439);
    // these plain config files are skipped.
    [Theory]
    [InlineData("config/app.yaml", "if: ${{ github.event_name == 'push' && always() }}")]
    [InlineData("settings/rules.json", "\"return\": \"case\", \"if\": \"a && b\"")]
    [InlineData("config/app.toml", "if = \"a || b\"")]
    [InlineData("package-lock.json", "\"if\": \"a && b\"")]
    [InlineData("yarn.lock", "if && return")]
    public void YamlAndJsonConfig_FollowTheChurnRule_AndAreNotCounted(string path, string line)
    {
        Assert.Equal(ChangedFileKind.Config, ChangedFileClassifier.Classify(path));
        Assert.True(ChangedFileClassifier.IsSkippedForChurn(path));

        var (conditional, branching, proxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(Diff(NewFile(path, [line, line])));

        Assert.Equal((0, 0, 1), (conditional, branching, proxy));
        Assert.Empty(contributions);
    }

    // A workflow's if: keys and run: scripts are decision logic (issue 439). Line 1: if: and && (2 conditionals). Line 3: if, || (2 conditionals)
    // and return (1 branch). Line 4: case (1 branch). Lines 2 and 5 have none.
    private static readonly string[] WorkflowLines =
    [
        "    if: ${{ github.event_name == 'push' && always() }}",
        "    run: |",
        "      if [ -z \"$TAG\" ] || [ \"$CI\" = true ]; then return 1; fi",
        "      case \"$MODE\" in release) echo r;; esac",
        "      echo done",
    ];

    [Theory]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData(".github/workflows/release.yaml")]
    [InlineData("azure-pipelines.yml")]
    public void ACiWorkflow_IfAndRunLines_AreCounted(string path)
    {
        Assert.Equal(ChangedFileKind.Config, ChangedFileClassifier.Classify(path));
        Assert.False(ChangedFileClassifier.IsSkippedForChurn(path));

        var (conditional, branching, proxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(Diff(NewFile(path, WorkflowLines)));

        Assert.Equal(4, conditional);
        Assert.Equal(2, branching);
        Assert.Equal(7, proxy);
        Assert.All(contributions, c => Assert.Equal(path, c.File));
        Assert.Equal(new[] { 1, 3, 4 }, contributions.Select(c => c.Line));
    }

    // A workflow-only pull request now gets the same signal from the cyclomatic dimension as from the cognitive one, which already read it.
    [Fact]
    public void AWorkflowOnlyDiff_RaisesTheCyclomaticProxy_LikeTheCognitiveProxy()
    {
        const string path = ".github/workflows/ci.yml";
        var diff = Diff(NewFile(path, WorkflowLines));

        var (_, _, proxy, _) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(diff);
        var (cognitive, _, _) = CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(diff);

        Assert.True(proxy > 1);
        Assert.True(cognitive > 0);
    }

    [Fact]
    public void APackageJson_IsCounted()
    {
        const string path = "web/package.json";
        // "if" and "&&" (2 conditionals), "return" (1 branch); an npm script holds shell logic.
        string[] lines = ["  \"scripts\": {", "    \"ci\": \"if [ -n \\\"$CI\\\" ]; then npm test && return 0; fi\"", "  }"];
        Assert.False(ChangedFileClassifier.IsSkippedForChurn(path));

        var (conditional, branching, proxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(Diff(NewFile(path, lines)));

        Assert.Equal((2, 1, 4), (conditional, branching, proxy));
        Assert.Equal(path, Assert.Single(contributions).File);
    }

    // A hunk with no +++ header before it has no file; its lines count, as before (the issue 432 review: an equivalent mutant).
    // The contribution has no file, so it is dropped from the list, but the totals hold it.
    [Fact]
    public void AHunkWithNoFileHeader_IsCounted()
    {
        var diff = Diff(new[] { "@@ -0,0 +1,4 @@" }.Concat(SourceLines.Select(l => "+" + l)));

        var (conditional, branching, proxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(diff);

        Assert.Equal((SourceConditionals, SourceBranches, SourceConditionals + SourceBranches + 1), (conditional, branching, proxy));
        Assert.Empty(contributions);
    }

    // "+++ /dev/null" names no file (a deleted file). A hunk after it counts, as before, even when the section before it was docs.
    [Fact]
    public void AHunkAfterDevNull_IsCounted_EvenAfterADocsFile()
    {
        var deleted = new[] { "diff --git a/gone.cs b/gone.cs", "deleted file mode 100644", "--- a/gone.cs", "+++ /dev/null", "@@ -1,4 +1,4 @@" }
            .Concat(SourceLines.Select(l => "+" + l));
        var diff = Diff(NewFile("README.md", ProseText()), deleted);

        var (conditional, branching, proxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(diff);

        Assert.Equal((SourceConditionals, SourceBranches, SourceConditionals + SourceBranches + 1), (conditional, branching, proxy));
        Assert.Empty(contributions);
    }

    // "else if" is one conditional, not an "else" and an "if"; the "? :" ternary is one more.
    [Fact]
    public void ElseIf_AndTheTernary_CountOnceEach()
    {
        var (conditional, branching, _, _) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(
            Diff(NewFile("src/a.ts", ["} else if (ready) {", "const x = ok ? 1 : 2;"])));

        Assert.Equal((2, 0), (conditional, branching));
    }

    // Nesting depth: braces in docs or JSON data are not code; a workflow's braces still are, as in the cognitive proxy.
    private static readonly string[] DeepBraces = ["{", "{", "{", "{", "{", "{", "{", "}", "}", "}", "}", "}", "}", "}"];

    [Theory]
    [InlineData("docs/samples/deep.cs")]
    [InlineData("README.md")]
    [InlineData("settings/data.json")]
    public void NestingDepth_SkipsDocsAndConfig(string path)
    {
        var (maxDepth, perFile) = NestingDepthAnalyzer.ComputeMaxNestingDepthWithLocations(Diff(NewFile(path, DeepBraces)));

        Assert.Equal(0, maxDepth);
        Assert.Empty(perFile);
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData("src/deep.cs")]
    public void NestingDepth_ReadsWorkflowsAndSource(string path)
    {
        var (maxDepth, perFile) = NestingDepthAnalyzer.ComputeMaxNestingDepthWithLocations(Diff(NewFile(path, DeepBraces)));

        Assert.Equal(7, maxDepth);
        Assert.Equal(path, Assert.Single(perFile).File);
    }

    [Fact]
    public void NestingDepth_ADocsOnlyDiff_HasNoFinding_AndUnclosedDocsBracesDoNotCarryOver()
    {
        ReviewHost.Skills.AstMetrics.AstMetricsCache.Reset();
        var docsOnly = new NestingDepthAnalyzer().Analyze(Context(Diff(NewFile("docs/deep.md", DeepBraces)), "docs/deep.md"));
        Assert.Empty(docsOnly.Findings);
        Assert.Equal(0, docsOnly.RawScore);

        // Unclosed braces in docs do not carry into the next file.
        var (maxDepth, _) = NestingDepthAnalyzer.ComputeMaxNestingDepthWithLocations(
            Diff(NewFile("README.md", ["{", "{", "{"]), NewFile("src/a.cs", ["{", "}"])));
        Assert.Equal(1, maxDepth);
    }

    // Each file starts at depth 0: braces that one source file leaves open do not add to the next file's depth.
    [Fact]
    public void NestingDepth_ResetsAtEachFile_WhenASourceFileLeavesBracesOpen()
    {
        var diff = Diff(NewFile("src/a.cs", ["{", "{", "{"]), NewFile("src/b.cs", ["{", "{", "}", "}"]));

        var (maxDepth, perFile) = NestingDepthAnalyzer.ComputeMaxNestingDepthWithLocations(diff);

        Assert.Equal(3, maxDepth);
        Assert.Equal(2, perFile.Single(f => f.File == "src/b.cs").MaxDepth);
    }

    // A manifest or deploy YAML under a docs folder is kept: the pipeline and manifest exception wins over the docs directory rule.
    [Theory]
    [InlineData("docs/site/package.json")]
    [InlineData("docs/deploy/app.yml")]
    public void APipelineOrManifestUnderDocs_IsCounted(string path)
    {
        Assert.Equal(ChangedFileKind.Documentation, ChangedFileClassifier.Classify(path));
        Assert.False(ChangedFileClassifier.IsSkippedForChurn(path));

        var (conditional, branching, _, _) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(Diff(NewFile(path, SourceLines)));

        Assert.Equal((SourceConditionals, SourceBranches), (conditional, branching));
    }

    // A nesting hunk with no file, or after +++ /dev/null, is read as before.
    [Fact]
    public void NestingDepth_ReadsAHunkWithNoFile()
    {
        var noHeader = Diff(new[] { "@@ -0,0 +1,2 @@", "+{", "+{" });
        var afterDevNull = Diff(NewFile("README.md", ["{"]), new[] { "--- a/gone.cs", "+++ /dev/null", "@@ -1,2 +1,2 @@", "+{", "+{" });

        Assert.Equal(2, NestingDepthAnalyzer.ComputeMaxNestingDepthWithLocations(noHeader).MaxDepth);
        Assert.Equal(2, NestingDepthAnalyzer.ComputeMaxNestingDepthWithLocations(afterDevNull).MaxDepth);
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
