using ReviewHost.Skills.AstMetrics;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// How <see cref="DiffLineWalker"/> follows a hunk's line counts, seen through the readers that use it: the AST metrics hunk ranges
/// (<see cref="DiffHunkParser"/>) and the cognitive complexity scores. A line written <c>+++ </c> inside a hunk is an added line whose text starts
/// with <c>++ </c>; after the hunk it is a file header.
/// </summary>
public class DiffLineWalkerTests
{
    private static string Diff(params string[] lines) => string.Join('\n', lines) + "\n";

    private static Dictionary<string, int> Scores(string diff) =>
        CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(diff).PerFile.ToDictionary(f => f.File, f => f.Score);

    // The hunk promises five new lines but holds one; the next section's diff --git line ends it, so the next +++ line names the next file.
    [Theory]
    [InlineData("diff --git a/src/y.cs b/src/y.cs")]
    [InlineData("diff --cc src/y.cs")]
    [InlineData("diff --combined src/y.cs")]
    public void ASectionStart_EndsAHunkWhoseCountsAreNotSpent(string sectionStart)
    {
        var diff = Diff(
            "diff --git a/src/x.cs b/src/x.cs", "--- a/src/x.cs", "+++ b/src/x.cs", "@@ -1,0 +1,5 @@", "+int a;",
            sectionStart, "--- a/src/y.cs", "+++ b/src/y.cs", "@@ -1,0 +1,1 @@", "+if (a && b) { }");

        Assert.Equal(new Dictionary<string, int> { ["src/y.cs"] = 2 }, Scores(diff));
        Assert.Equal(new[] { "src/x.cs", "src/y.cs" }, DiffHunkParser.Parse(diff).Keys.Order(StringComparer.Ordinal));
    }

    // A "\ No newline at end of file" marker counts against neither side, so the hunk still holds the added line after it, though that line is
    // written "+++ ".
    [Fact]
    public void ANoNewlineMarker_CountsAgainstNeitherSide()
    {
        var diff = Diff(
            "diff --git a/src/x.cs b/src/x.cs", "--- a/src/x.cs", "+++ b/src/x.cs", "@@ -1,2 +1,2 @@", " keep",
            "\\ No newline at end of file", "+++ b/src/z.cs if (a) {", "-gone");

        Assert.Equal(new Dictionary<string, int> { ["src/x.cs"] = 1 }, Scores(diff));
    }

    // Git writes "@@ -1 +1 @@" for every one-line hunk: a count that is left out is 1, so the hunk holds the one added line, though it is written "+++ ".
    [Fact]
    public void ALeftOutCount_IsOne()
    {
        var diff = Diff(
            "diff --git a/src/x.cs b/src/x.cs", "--- a/src/x.cs", "+++ b/src/x.cs", "@@ -1 +1 @@", "-a", "+++ b/src/w.cs if (b) {");

        Assert.Equal(new Dictionary<string, int> { ["src/x.cs"] = 1 }, Scores(diff));
        Assert.Equal(new[] { new DiffHunkParser.ChangedRange(1, 1) }, DiffHunkParser.Parse(diff)["src/x.cs"]);
    }
}
