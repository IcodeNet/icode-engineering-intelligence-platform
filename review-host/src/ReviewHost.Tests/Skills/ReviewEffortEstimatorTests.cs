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
        Assert.Equal(40, effort.Minutes);
        var driver = Assert.Single(effort.Drivers);
        Assert.Equal(new ReviewEffortDriver("Lines", 2, "310 changed lines (+270 -40)."), driver);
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
