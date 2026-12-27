using ReviewHost.Contracts;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The cognitive complexity diff proxy scores source files only. It leaves out the documentation, binary and config-only files that hotspot churn
/// leaves out (<see cref="ChangedFileClassifier.IsSkippedForChurn"/>), so the words <c>if</c>, <c>do</c>, <c>for</c> and <c>while</c> in prose add
/// nothing to the total, to the score of a file or to the summary's list of top files.
/// </summary>
public class CognitiveComplexityProxyFileKindsTests
{
    // Each line of prose holds four keywords at nesting level 0, so it would score 4 if it were read as code.
    private const string Prose = "- if a step fails, do it again for each file while the queue is open.";
    private const int ProseLines = 10;

    // An if with a logical operator (2), a for one level in (2) and an if two levels in (3): 7 a block, and the braces close again.
    private static readonly string[] SourceBlock = ["if (a && b) {", "  for (const x of xs) {", "    if (x) {", "    }", "  }", "}"];
    private const int SourceBlockScore = 7;
    private const int SourceBlocks = 5;

    private static IEnumerable<string> NewFile(string path, IReadOnlyCollection<string> lines) =>
        new[] { $"diff --git a/{path} b/{path}", "new file mode 100644", "--- /dev/null", $"+++ b/{path}", $"@@ -0,0 +1,{lines.Count} @@" }
            .Concat(lines.Select(l => "+" + l));

    private static string[] ProseText() => Enumerable.Repeat(Prose, ProseLines).ToArray();

    private static string[] SourceText() => Enumerable.Range(0, SourceBlocks).SelectMany(_ => SourceBlock).ToArray();

    private static string Diff(params IEnumerable<string>[] files) => string.Join('\n', files.SelectMany(f => f)) + "\n";

    private static DimensionResult Analyze(string diff, params string[] changedFiles) =>
        new CognitiveComplexityAnalyzer().Analyze(new ReviewContext { RepoRoot = "/tmp", ChangedFiles = changedFiles, UnifiedDiff = diff });

    [Theory]
    [InlineData("docs/design/order-retries.md")]
    [InlineData("README.md")]
    [InlineData("notes/release.txt")]
    [InlineData("config/app.yaml")]
    public void ADocsOrConfigOnlyChange_HasNoCognitiveComplexityFinding(string path)
    {
        var diff = Diff(NewFile(path, ProseText()));

        var (total, perFile, skipped) = CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(diff);
        var result = Analyze(diff, path);

        Assert.Equal(0, total);
        Assert.Empty(perFile);
        Assert.Equal(1, skipped);
        Assert.DoesNotContain(result.Findings, f => f.Id == "PrRisk-CognitiveComplexity");
        Assert.Equal(0, result.RawScore);
        Assert.Equal("Cognitive complexity: 0 (proxy, threshold 30). 1 changed file(s) skipped as documentation, config or binary.", result.Summary);
    }

    // The same prose in a source file is scored, so the test above would fail if documentation were read as code.
    [Fact]
    public void TheSameProse_InASourceFile_IsScored()
    {
        var (total, _, skipped) = CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(Diff(NewFile("scripts/retry.sh", ProseText())));

        Assert.Equal(4 * ProseLines, total);
        Assert.Equal(0, skipped);
    }

    [Fact]
    public void AMixedChange_CountsOnlyItsSourceFiles_AndTheScoreDropsByTheDocsShare()
    {
        const string source = "src/orders/rules.ts";
        const string doc = "docs/design/order-retries.md";
        var mixed = Diff(NewFile(source, SourceText()), NewFile(doc, ProseText()));
        // The control: the prose under a source name is scored, so the mixed total is lower by exactly the prose's share.
        var allScored = Diff(NewFile(source, SourceText()), NewFile("src/orders/notes.ts", ProseText()));

        var (total, perFile, skipped) = CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(mixed);
        var (allTotal, _, _) = CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(allScored);
        var result = Analyze(mixed, source, doc);

        Assert.Equal(SourceBlockScore * SourceBlocks, total);
        Assert.Equal(allTotal - 4 * ProseLines, total);
        Assert.Equal(source, Assert.Single(perFile).File);
        Assert.Equal(1, skipped);
        var finding = Assert.Single(result.Findings, f => f.Id == "PrRisk-CognitiveComplexity");
        Assert.Equal(source, finding.File);
        Assert.Equal(1, finding.Line);
        Assert.Equal($"Cognitive complexity of added code is {total}; threshold is 30. This file contributes {total} cognitive complexity.", finding.Message);
        Assert.Equal(
            $"Cognitive complexity: {total} (proxy, threshold 30). Top: `{source}` (line 1) ({total}). 1 changed file(s) skipped as documentation, config or binary.",
            result.Summary);
    }

    // Hotspot churn keeps CI definitions, because their churn is a defect signal; the proxy uses the same filter, so a workflow's conditions still count.
    [Fact]
    public void ACiWorkflow_IsStillScored_AsHotspotChurnKeepsIt()
    {
        var (total, perFile, skipped) = CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(
            Diff(NewFile(".github/workflows/ci.yml", ["    if: github.event_name == 'push' && github.ref == 'refs/heads/main'"])));

        Assert.Equal(2, total);
        Assert.Equal(".github/workflows/ci.yml", Assert.Single(perFile).File);
        Assert.Equal(0, skipped);
    }
}
