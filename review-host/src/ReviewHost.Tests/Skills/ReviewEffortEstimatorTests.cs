using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>The review effort estimate of run-summary.json: the weights, the bands, the drivers and what counts as a line, a file, a module and a test.</summary>
public class ReviewEffortEstimatorTests
{
    private static string FileDiff(string path, int added, int removed)
    {
        var lines = new List<string> { $"diff --git a/{path} b/{path}", $"--- a/{path}", $"+++ b/{path}", $"@@ -1,{removed + 1} +1,{added + 1} @@", " context" };
        lines.AddRange(Enumerable.Range(0, removed).Select(i => $"-old {i}"));
        lines.AddRange(Enumerable.Range(0, added).Select(i => $"+new {i}"));
        return string.Join('\n', lines) + "\n";
    }

    // A diff of one file with the given removed and added lines, written as they are (without the + or -), in one hunk.
    private static string LinesDiff(string path, IReadOnlyList<string> removed, IReadOnlyList<string> added)
    {
        var lines = new List<string> { $"diff --git a/{path} b/{path}", $"--- a/{path}", $"+++ b/{path}", $"@@ -1,{removed.Count + 1} +1,{added.Count + 1} @@", " context" };
        lines.AddRange(removed.Select(l => "-" + l));
        lines.AddRange(added.Select(l => "+" + l));
        return string.Join('\n', lines) + "\n";
    }

    private static PrRiskMetricsSummary Hotspot(double rawScore) => new()
    {
        RiskTier = "Low",
        DimensionScores = new[] { new DimensionScoreEntry { Name = "HotspotChurn", RawScore = rawScore, Level = "High", Summary = "s" } }
    };

    [Theory]
    [InlineData(0, 0)]
    [InlineData(50, 0)]
    [InlineData(51, 1)]
    [InlineData(200, 1)]
    [InlineData(201, 2)]
    [InlineData(500, 2)]
    [InlineData(501, 3)]
    [InlineData(1000, 3)]
    [InlineData(1001, 4)]
    [InlineData(2000, 4)]
    [InlineData(2001, 5)]
    [InlineData(100000, 5)]
    public void LinePoints_FollowTheBands(int lines, int points) =>
        Assert.Equal(points, ReviewEffortWeights.PointsFor(lines, ReviewEffortWeights.LineBands));

    [Theory]
    [InlineData(15, 0)]
    [InlineData(16, 1)]
    [InlineData(30, 1)]
    [InlineData(31, 2)]
    public void FilePoints_FollowTheBands(int files, int points) =>
        Assert.Equal(points, ReviewEffortWeights.PointsFor(files, ReviewEffortWeights.FileBands));

    [Theory]
    [InlineData(1, 0)]
    [InlineData(3, 0)]
    [InlineData(4, 1)]
    [InlineData(5, 1)]
    [InlineData(6, 2)]
    public void ModulePoints_FollowTheBands(int modules, int points) =>
        Assert.Equal(points, ReviewEffortWeights.PointsFor(modules, ReviewEffortWeights.ModuleBands));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 3)]
    [InlineData(5, 4)]
    [InlineData(6, 4)]
    [InlineData(7, 5)]
    [InlineData(11, 5)]
    public void Score_FollowsThePointBands(int points, int score) => Assert.Equal(score, ReviewEffortWeights.ScoreFor(points));

    [Theory]
    [InlineData(0, 0, 5)]
    [InlineData(10, 1, 10)]
    [InlineData(254, 2, 35)]
    [InlineData(991, 12, 120)]
    [InlineData(5000, 80, 240)]
    public void Minutes_AreFivePlusLinesAndFiles_RoundedUpToFive_AndCapped(int lines, int files, int minutes) =>
        Assert.Equal(minutes, ReviewEffortWeights.MinutesFor(lines, files));

    [Theory]
    // The floor: no line and no file is the 5 base minutes, and a negative count reads as zero.
    [InlineData(0.0, 0, 5)]
    [InlineData(-10.0, -1, 5)]
    // Exact multiples of 5 stay where they are; the smallest step past one rounds up to the next.
    [InlineData(50.0, 0, 10)]
    [InlineData(50.25, 0, 15)]
    [InlineData(150.0, 0, 20)]
    [InlineData(140.0, 6, 25)]
    [InlineData(140.25, 6, 30)]
    // The mix of 304 source and 566 test lines in 3 files: 5 + 0.1 x 445.5 + 3 files = 52.55, rounded up to 55.
    [InlineData(445.5, 3, 55)]
    // The cap: 5 + 0.1 x 2350 = 240 exactly, and anything above it says 240 too.
    [InlineData(2350.0, 0, 240)]
    [InlineData(2350.25, 0, 240)]
    [InlineData(100000.0, 500, 240)]
    public void Minutes_OfWeightedLines_RoundUpToFive_AtTheBoundaries(double lines, int files, int minutes) =>
        Assert.Equal(minutes, ReviewEffortWeights.MinutesFor(lines, files));

    [Theory]
    [InlineData(304, 566, 0, 445.5)]
    [InlineData(0, 200, 0, 50.0)]
    [InlineData(0, 1, 0, 0.25)]
    [InlineData(0, 0, 3, 0.6)]
    [InlineData(0, 0, 750, 150.0)]
    [InlineData(10, 3, 7, 12.15)]
    [InlineData(-5, -5, -5, 0.0)]
    public void WeightedLines_AreSourcePlusAQuarterPerTestLinePlusAFifthPerMovedLine(int source, int test, int moved, double weighted) =>
        Assert.Equal(weighted, ReviewEffortWeights.WeightedLines(source, test, moved));

    [Fact]
    public void FiveMinutesPerFiftyMovedLines_StayAtAnExactMultipleOfFive()
    {
        // 750 moved lines weigh 150 lines, and 5 + 0.1 x 150 is 20 minutes exactly. 20 is exact here; the three-decimal rounding in MinutesFor is a guard that would keep 20 at 20, and not push it to 25, if a floating-point sum came out a hair above 20.
        var weighted = ReviewEffortWeights.WeightedLines(0, 0, 750);
        Assert.Equal(20, ReviewEffortWeights.MinutesFor(weighted, 0));
    }

    [Theory]
    [InlineData(50.0, 0)]
    [InlineData(50.25, 1)]
    [InlineData(200.0, 1)]
    [InlineData(445.5, 2)]
    public void LinePoints_ReadFractionalWeightedLines(double lines, int points) =>
        Assert.Equal(points, ReviewEffortWeights.PointsFor(lines, ReviewEffortWeights.LineBands));

    [Fact]
    public void TheWeightsAreTheDocumentedOnes()
    {
        Assert.Equal(new[] { 50, 200, 500, 1000, 2000 }, ReviewEffortWeights.LineBands);
        Assert.Equal(new[] { 15, 30 }, ReviewEffortWeights.FileBands);
        Assert.Equal(new[] { 3, 5 }, ReviewEffortWeights.ModuleBands);
        Assert.Equal(new[] { 0, 2, 4, 6 }, ReviewEffortWeights.ScoreBands);
        Assert.Equal(1, ReviewEffortWeights.HotspotPoints);
        Assert.Equal(1, ReviewEffortWeights.NoTestsPoints);
        Assert.Equal(240, ReviewEffortWeights.MaxMinutes);
        Assert.Equal(5, ReviewEffortWeights.BaseMinutes);
        Assert.Equal(0.1, ReviewEffortWeights.MinutesPerLine);
        Assert.Equal(1, ReviewEffortWeights.MinutesPerFile);
        Assert.Equal(0.25, ReviewEffortWeights.TestLineWeight);
        Assert.Equal(0.2, ReviewEffortWeights.MovedLineWeight);
        Assert.Equal(3, ReviewEffortWeights.MinMovedLineLength);
    }

    [Fact]
    public void ADocumentationOnlyChange_ScoresOne_WithNoDriver()
    {
        var diff = FileDiff("docs/guide.md", 120, 30) + FileDiff("README.md", 10, 2);
        var effort = ReviewEffortEstimator.Estimate(new[] { "docs/guide.md", "README.md" }, diff, Hotspot(1.0))!;

        Assert.Equal(1, effort.Score);
        Assert.Equal(5, effort.Minutes);
        Assert.Equal(0, effort.Files);
        Assert.Equal(2, effort.SkippedFiles);
        Assert.Equal(0, effort.LinesAdded);
        Assert.Empty(effort.Drivers);
    }

    [Fact]
    public void OneFeatureWithTests_ScoresTwoOrThree()
    {
        var diff = FileDiff("src/orders/export.ts", 180, 40) + FileDiff("src/orders/export.test.ts", 90, 0) + FileDiff("docs/orders.md", 20, 0);
        var effort = ReviewEffortEstimator.Estimate(new[] { "src/orders/export.ts", "src/orders/export.test.ts", "docs/orders.md" }, diff, Hotspot(0.4))!;

        Assert.Equal(310, effort.LinesAdded + effort.LinesRemoved);
        Assert.Equal(2, effort.Files);
        Assert.Equal(1, effort.Modules);
        Assert.True(effort.TestsChanged);
        Assert.False(effort.Hotspot);
        Assert.Equal(2, effort.Score);
        // 220 source lines + 0.25 x 90 test lines = 242.5 weighted lines; 5 + 24.25 + 2 files = 31.25, rounded up to 35 (40 when test lines weighed 1).
        Assert.Equal((220, 90, 0, 242.5), (effort.SourceLines, effort.TestLines, effort.MovedLines, effort.WeightedLines));
        Assert.Equal(35, effort.Minutes);
        var driver = Assert.Single(effort.Drivers);
        Assert.Equal(new ReviewEffortDriver("Lines", 2, "242.5 weighted lines from 310 changed lines (+270 -40): 220 source lines, 90 test lines at a quarter."), driver);
    }

    [Fact]
    public void A304SourceAnd566TestLineMix_Is55Minutes_NotThe95OfEqualWeights()
    {
        // A recent pull request of this repository: SarifIngest.cs +201 -103 and two test files +532 and +34; 304 source lines and 566 test lines in 3 files.
        const string source = "review-host/src/ReviewHost.Core/SarifIngest.cs";
        const string tests = "review-host/src/ReviewHost.Tests/Core/SarifIngestTests.cs";
        const string moreTests = "review-host/src/ReviewHost.Tests/Core/SarifIngestLimitsTests.cs";
        var diff = FileDiff(source, 201, 103) + FileDiff(tests, 532, 0) + FileDiff(moreTests, 34, 0);
        var effort = ReviewEffortEstimator.Estimate(new[] { source, tests, moreTests }, diff, null)!;

        Assert.Equal((201 + 532 + 34, 103), (effort.LinesAdded, effort.LinesRemoved));
        Assert.Equal((304, 566, 0), (effort.SourceLines, effort.TestLines, effort.MovedLines));
        Assert.Equal(445.5, effort.WeightedLines);
        Assert.Equal(3, effort.Files);
        // 5 + 0.1 x 445.5 + 3 = 52.55, rounded up to 55. With every line at 1 it was 5 + 87 + 3 = 95.
        Assert.Equal(55, effort.Minutes);
        Assert.Equal(95, ReviewEffortWeights.MinutesFor(870, 3));
        // 445.5 weighted lines are over 200, so 2 line points and score 2 (870 lines were 3 points and score 3).
        var driver = Assert.Single(effort.Drivers);
        Assert.Equal(new ReviewEffortDriver("Lines", 2, "445.5 weighted lines from 870 changed lines (+767 -103): 304 source lines, 566 test lines at a quarter."), driver);
        Assert.Equal(2, effort.Score);
    }

    [Fact]
    public void ATestOnlyChange_WeighsAQuarter()
    {
        var diff = FileDiff("tests/test_orders.py", 200, 0);
        var effort = ReviewEffortEstimator.Estimate(new[] { "tests/test_orders.py" }, diff, null)!;

        Assert.Equal((0, 200, 0, 50.0), (effort.SourceLines, effort.TestLines, effort.MovedLines, effort.WeightedLines));
        // 5 + 0.1 x 50 + 1 file = 11, rounded up to 15 (30 at equal weights); 50 weighted lines are not over the first band, so no driver and score 1.
        Assert.Equal(15, effort.Minutes);
        Assert.Empty(effort.Drivers);
        Assert.Equal(1, effort.Score);
        Assert.True(effort.TestsChanged);
    }

    [Fact]
    public void AMovedBlock_WeighsAFifth_OnBothSides()
    {
        var block = Enumerable.Range(0, 40).Select(i => $"    var value{i} = Compute(input, {i});").ToList();
        var diff = LinesDiff("src/orders/Export.cs", block, []) + LinesDiff("src/orders/ExportHelpers.cs", [], block.Select(l => l.Trim()).ToList());
        var effort = ReviewEffortEstimator.Estimate(new[] { "src/orders/Export.cs", "src/orders/ExportHelpers.cs" }, diff, null)!;

        // 40 removed and 40 added copies, so 80 moved lines at 0.2: 16 weighted lines, and 5 + 1.6 + 2 files = 8.6, rounded up to 10 (15 at equal weights).
        Assert.Equal((0, 0, 80, 16.0), (effort.SourceLines, effort.TestLines, effort.MovedLines, effort.WeightedLines));
        Assert.Equal(10, effort.Minutes);
        Assert.DoesNotContain(effort.Drivers, d => d.Signal == "Lines");
        Assert.Equal("16 weighted lines from 80 changed lines (+40 -40): 0 source lines, 80 moved lines at a fifth.",
            ReviewEffortEstimator.LinesDetail(new ReviewEffortLineSplit(40, 40, 0, 0, 80), 16));
    }

    [Fact]
    public void MovedLines_MatchWithinOneFile_AndInTestFiles()
    {
        var diff = "diff --git a/src/a.ts b/src/a.ts\n--- a/src/a.ts\n+++ b/src/a.ts\n@@ -1,2 +1,1 @@\n-const total = sum(items);\n x\n@@ -10,1 +9,2 @@\n y\n+const total = sum(items);\n"
                 + LinesDiff("src/a.test.ts", ["expect(total).toBe(3);"], ["  expect(total).toBe(3);", "expect(other).toBe(4);"]);
        var split = ReviewEffortEstimator.SplitLines(new[] { "src/a.ts", "src/a.test.ts" }, diff);

        // The source line moved between two hunks of one file; the test line only changed its indentation; one new test line remains.
        Assert.Equal(new ReviewEffortLineSplit(3, 2, 0, 1, 4), split);
    }

    [Fact]
    public void ShortAndPunctuationOnlyLines_NeverCountAsMoved()
    {
        string[] lines = ["}", "{", "", "  ", "});", "]);", "ok"];
        var diff = LinesDiff("src/a.cs", lines, []) + LinesDiff("src/b.cs", [], lines);
        var split = ReviewEffortEstimator.SplitLines(new[] { "src/a.cs", "src/b.cs" }, diff);
        Assert.Equal(new ReviewEffortLineSplit(7, 7, 14, 0, 0), split);
    }

    [Fact]
    public void ATextAddedMoreOftenThanRemoved_MovesOnlyAsManyCopiesAsWereRemoved()
    {
        var diff = LinesDiff("src/a.cs", ["return result;"], []) + LinesDiff("src/b.cs", [], ["return result;", "return result;", "return result;"]);
        var split = ReviewEffortEstimator.SplitLines(new[] { "src/a.cs", "src/b.cs" }, diff);
        // One removed and one added copy are moved; the two other added copies are source lines.
        Assert.Equal(new ReviewEffortLineSplit(3, 1, 2, 0, 2), split);
        Assert.Equal(split.Added + split.Removed, split.Source + split.Test + split.Moved);
    }

    [Fact]
    public void ALineRemovedInSourceAndAddedInATestFile_IsMovedOnBothSides()
    {
        var diff = LinesDiff("src/Orders.cs", ["var total = Sum(items);"], []) + LinesDiff("tests/OrdersTests.cs", [], ["var total = Sum(items);"]);
        var split = ReviewEffortEstimator.SplitLines(new[] { "src/Orders.cs", "tests/OrdersTests.cs" }, diff);
        // One moved pair: the added copy in the test file weighs a fifth, not a quarter. This test pins that weight and does not depend on the order
        // of source and test copies; UnevenCopies_GiveTheMovedWeightToSourceCopiesFirst_WhateverTheOrderOfTheFiles tests the order.
        Assert.Equal(new ReviewEffortLineSplit(1, 1, 0, 0, 2), split);
    }

    [Fact]
    public void UnevenCopies_GiveTheMovedWeightToSourceCopiesFirst_WhateverTheOrderOfTheFiles()
    {
        // One copy is removed in source and two are added: one in a test file, listed first, and one in another source file.
        var diff = LinesDiff("tests/OrdersTests.cs", [], ["var total = Sum(items);"]) + LinesDiff("src/Orders.cs", ["var total = Sum(items);"], [])
                 + LinesDiff("src/OrderTotals.cs", [], ["var total = Sum(items);"]);
        var split = ReviewEffortEstimator.SplitLines(new[] { "tests/OrdersTests.cs", "src/Orders.cs", "src/OrderTotals.cs" }, diff);
        // The source copy in src/OrderTotals.cs is the moved one; the copy in the test file is a test line at a quarter.
        Assert.Equal(new ReviewEffortLineSplit(2, 1, 0, 1, 2), split);
    }

    [Fact]
    public void MovedLines_OnlyMatchInCountedFiles()
    {
        // A line removed from documentation or from a file that was not analysed is not a source of moved lines.
        var diff = LinesDiff("docs/guide.md", ["Compute the order total first."], []) + LinesDiff("src/huge.cs", ["var total = Sum(items);"], [])
                 + LinesDiff("src/a.cs", [], ["Compute the order total first.", "var total = Sum(items);"]);
        var split = ReviewEffortEstimator.SplitLines(new[] { "src/a.cs" }, diff);
        Assert.Equal(new ReviewEffortLineSplit(2, 0, 2, 0, 0), split);
    }

    [Theory]
    [InlineData("    var total = Sum(items);  ", "var total = Sum(items);")]
    [InlineData("abc", "abc")]
    [InlineData("a1;", "a1;")]
    [InlineData("ab", null)]
    [InlineData("  ab  ", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("});", null)]
    [InlineData("// --", null)]
    public void MovedKey_IsTheTrimmedText_OfALineOfThreeCharactersWithALetterOrDigit(string line, string? key) =>
        Assert.Equal(key, ReviewEffortEstimator.MovedKey(line));

    [Fact]
    public void MovedBudget_IsTheSmallerCountPerText_AndLeavesOutTextsOnOneSideOnly()
    {
        var budget = ReviewEffortEstimator.MovedBudget(
            ["return result;", "return result;", "  log(x);", "only removed", "}"],
            ["return result;", "log(x);", "log(x);", "only added", "}"]);
        Assert.Equal(new Dictionary<string, int> { ["return result;"] = 1, ["log(x);"] = 1 }, budget);
    }

    [Fact]
    public void ChangedLineTexts_KeepsTheOrder_DropsTheSignAndCarriageReturn_AndSkipsNoNewlineMarkers()
    {
        var diff = "diff --git a/src/a.cs b/src/a.cs\r\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -1,2 +1,2 @@\n-first\r\n-second\n\\ No newline at end of file\n+third\n+fourth\n";
        var texts = ReviewEffortEstimator.ChangedLineTexts(diff)["src/a.cs"];
        Assert.Equal(new[] { "first", "second" }, texts.Removed);
        Assert.Equal(new[] { "third", "fourth" }, texts.Added);
    }

    [Fact]
    public void ChangedLineTexts_EndsAHunkEarlyAtANewSection_AndReadsHeaderLookalikesInsideAHunkAsContent()
    {
        // The first hunk says 5 new lines but stops after 2 at the next section; "++ x" and "-- y" inside a hunk are content.
        var diff = "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -1,1 +1,5 @@\n+++ x\n--- y\n"
                 + "diff --git a/src/b.cs b/src/b.cs\n--- a/src/b.cs\n+++ b/src/b.cs\n@@ -0,0 +1 @@\n+only\n+outside the hunk\n";
        var texts = ReviewEffortEstimator.ChangedLineTexts(diff);
        Assert.Equal(new[] { "++ x" }, texts["src/a.cs"].Added);
        Assert.Equal(new[] { "-- y" }, texts["src/a.cs"].Removed);
        // A hunk header without a count means 1 line, so the second added line is outside the hunk and not read.
        Assert.Equal(new[] { "only" }, texts["src/b.cs"].Added);
        Assert.Empty(texts["src/b.cs"].Removed);
    }

    [Fact]
    public void ChangedLineTexts_ReadsNothingBeforeAFileHeader_OrFromAnEmptyDiff()
    {
        Assert.Empty(ReviewEffortEstimator.ChangedLineTexts(null));
        Assert.Empty(ReviewEffortEstimator.ChangedLineTexts(""));
        Assert.Empty(ReviewEffortEstimator.ChangedLineTexts("@@ -1,1 +1,1 @@\n-a\n+b\n"));
    }

    [Fact]
    public void Build_WithOnlyCounts_TreatsEveryLineAsASourceLine()
    {
        var effort = ReviewEffortEstimator.Build(added: 300, removed: 120, files: 9, skippedFiles: 0, modules: 2, testsChanged: true, sourceChanged: true, hotspot: false);
        Assert.Equal((420, 0, 0, 420.0), (effort.SourceLines, effort.TestLines, effort.MovedLines, effort.WeightedLines));
        Assert.Equal("420 changed lines (+300 -120).", effort.Drivers.Single(d => d.Signal == "Lines").Detail);
    }

    [Fact]
    public void AVeryLargeCrossModuleChange_ScoresFive()
    {
        var files = Enumerable.Range(0, 40).Select(i => $"services/svc{i % 8}/handler{i}.cs").ToList();
        var diff = string.Concat(files.Select(f => FileDiff(f, 60, 10)));
        var effort = ReviewEffortEstimator.Estimate(files, diff, Hotspot(1.0))!;

        Assert.Equal(2800, effort.LinesAdded + effort.LinesRemoved);
        Assert.Equal(8, effort.Modules);
        Assert.Equal(5, effort.Score);
        Assert.Equal(240, effort.Minutes);
        Assert.Equal(new[] { "Lines", "Files", "Modules", "Hotspot", "NoTests" }, effort.Drivers.Select(d => d.Signal));
        Assert.Equal(11, effort.Points);
    }

    [Fact]
    public void Drivers_AreOrderedByPoints_ThenBySignal()
    {
        var effort = ReviewEffortEstimator.Build(added: 30, removed: 0, files: 40, skippedFiles: 0, modules: 4, testsChanged: false, sourceChanged: true, hotspot: true);
        Assert.Equal(new[] { "Files", "Modules", "Hotspot", "NoTests" }, effort.Drivers.Select(d => d.Signal));
        Assert.Equal(new[] { 2, 1, 1, 1 }, effort.Drivers.Select(d => d.Points));
        Assert.Equal(5, effort.Points);
        Assert.Equal(4, effort.Score);
    }

    [Fact]
    public void NoTests_IsADriverOnlyWhenSourceChangedWithoutATest()
    {
        Assert.Contains(ReviewEffortEstimator.Build(10, 0, 1, 0, 1, testsChanged: false, sourceChanged: true, hotspot: false).Drivers, d => d.Signal == "NoTests");
        Assert.DoesNotContain(ReviewEffortEstimator.Build(10, 0, 1, 0, 1, testsChanged: true, sourceChanged: true, hotspot: false).Drivers, d => d.Signal == "NoTests");
        Assert.DoesNotContain(ReviewEffortEstimator.Build(10, 0, 1, 0, 1, testsChanged: true, sourceChanged: false, hotspot: false).Drivers, d => d.Signal == "NoTests");
    }

    [Fact]
    public void NoTests_IsNotEarnedByADependencyOrCiOnlyChange()
    {
        var diff = FileDiff("package.json", 2, 1) + FileDiff(".github/workflows/ci.yml", 4, 2);
        var effort = ReviewEffortEstimator.Estimate(new[] { "package.json", ".github/workflows/ci.yml" }, diff, null)!;
        Assert.Equal(2, effort.Files);
        Assert.DoesNotContain(effort.Drivers, d => d.Signal == "NoTests");

        var withSource = ReviewEffortEstimator.Estimate(new[] { "package.json", "src/orders/export.ts" }, FileDiff("package.json", 2, 1) + FileDiff("src/orders/export.ts", 3, 0), null)!;
        Assert.Contains(withSource.Drivers, d => d.Signal == "NoTests");
    }

    [Fact]
    public void FilesInTheDiffThatWereNotAnalysed_AddNoLinesOrFiles()
    {
        var diff = FileDiff("src/orders/export.ts", 10, 0) + FileDiff("src/orders/huge.ts", 5000, 0);
        var effort = ReviewEffortEstimator.Estimate(new[] { "src/orders/export.ts" }, diff, null)!;
        Assert.Equal(1, effort.Files);
        Assert.Equal(10, effort.LinesAdded);
        Assert.Equal(0, effort.SkippedFiles);
    }

    [Fact]
    public void Hotspot_CountsOnlyAtTheFullDimensionScore_AndNotWithoutPrRisk()
    {
        var diff = FileDiff("src/a.py", 5, 0) + FileDiff("tests/test_a.py", 5, 0);
        var files = new[] { "src/a.py", "tests/test_a.py" };
        Assert.True(ReviewEffortEstimator.Estimate(files, diff, Hotspot(1.0))!.Hotspot);
        Assert.False(ReviewEffortEstimator.Estimate(files, diff, Hotspot(0.9))!.Hotspot);
        Assert.False(ReviewEffortEstimator.Estimate(files, diff, null)!.Hotspot);
    }

    [Fact]
    public void NoDiff_GivesNoEstimate() => Assert.Null(ReviewEffortEstimator.Estimate(new[] { "src/a.ts" }, null, null));

    [Theory]
    [InlineData("package-lock.json", false)]
    [InlineData("yarn.lock", false)]
    [InlineData("src/Acme.Orders/packages.lock.json", false)]
    [InlineData("src/Forms/Main.Designer.cs", false)]
    [InlineData("src/Models/Order.g.cs", false)]
    [InlineData("src/api/client.generated.ts", false)]
    [InlineData("web/app.min.js", false)]
    [InlineData("web/app.js.map", false)]
    [InlineData("assets/logo.png", false)]
    [InlineData("config/settings.yml", false)]
    [InlineData(".github/workflows/ci.yml", true)]
    [InlineData("package.json", true)]
    [InlineData("src/orders/export.ts", true)]
    [InlineData("scripts/build.sh", true)]
    public void Counts_LeavesOutTheFilesTheClassifierSkipsAndGeneratedFiles(string path, bool counts) =>
        Assert.Equal(counts, ReviewEffortEstimator.Counts(path));

    [Theory]
    [InlineData("src/orders/export.test.ts", true)]
    [InlineData("src/Acme.Orders.Tests/ExportTests.cs", true)]
    [InlineData("tests/test_export.py", true)]
    [InlineData("scripts/tests/test-build.sh", true)]
    [InlineData("internal/export_test.go", true)]
    [InlineData("src/orders/export.ts", false)]
    [InlineData("src/orders/contest.ts", false)]
    public void IsTest_RecognisesTheStacksAndCommonLayouts(string path, bool isTest) =>
        Assert.Equal(isTest, ReviewEffortEstimator.IsTest(path));

    [Theory]
    [InlineData("src/orders/export.ts", "src/orders")]
    [InlineData("src/orders/deep/export.ts", "src/orders")]
    [InlineData("scripts/build.sh", "scripts")]
    [InlineData("Makefile", ".")]
    public void ModuleOf_IsTheFirstTwoDirectoryLevels(string path, string module) =>
        Assert.Equal(module, ReviewEffortEstimator.ModuleOf(path));

    [Fact]
    public void CountLines_CountsDeletedFilesUnderTheOldPath_AndIgnoresHeaderLookalikesInsideHunks()
    {
        var diff = "diff --git a/src/old.ts b/src/old.ts\ndeleted file mode 100644\n--- a/src/old.ts\n+++ /dev/null\n@@ -1,2 +0,0 @@\n-a\n-b\n"
                 + "diff --git a/src/new.ts b/src/new.ts\n--- a/src/new.ts\n+++ b/src/new.ts\n@@ -1,1 +1,3 @@\n x\n+++ not a header\n+--- not a header\n"
                 + "\\ No newline at end of file\n";
        var counts = ReviewEffortEstimator.CountLines(diff);
        Assert.Equal((0, 2), counts["src/old.ts"]);
        Assert.Equal((2, 0), counts["src/new.ts"]);
    }
}

/// <summary>The <c>report.reviewEffort.enabled</c> policy switch.</summary>
public class ReviewEffortPolicyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-effort-{Guid.NewGuid():N}");

    public ReviewEffortPolicyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public void IsOnByDefault_AndOffOnlyWhenSetToFalse()
    {
        Assert.True(PolicyLoader.LoadReportReviewEffort(Path.Combine(_dir, "missing.yml")).Enabled);
        Assert.True(PolicyLoader.LoadReportReviewEffort(Write("gate:\n  failThreshold: Major\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportReviewEffort(Write("report:\n  annotations:\n    minSeverity: Info\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportReviewEffort(Write("report:\n  reviewEffort: {}\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportReviewEffort(Write("report:\n  reviewEffort:\n    enabled: true\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportReviewEffort(Write("report:\n  reviewEffort:\n    enabled: false\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportReviewEffort(Write("report:\n  reviewEffort:\n    enabled: off\n")).Enabled);
    }

    [Fact]
    public void AnUnrecognisedValue_StaysOn_WithOneWarning_AndTheKeyIsKnown()
    {
        var path = Write("report:\n  reviewEffort:\n    enabled: maybe\n");
        Assert.True(PolicyLoader.LoadReportReviewEffort(path).Enabled);
        Assert.Equal("report.reviewEffort.enabled: 'maybe' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
        Assert.Empty(PolicyDiagnostics.StructureWarnings(Write("report:\n  reviewEffort:\n    enabled: false\n")));
    }
}
