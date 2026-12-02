using System.Diagnostics;
using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

public class HotspotChurnAnalyzerTests : IDisposable
{
    private const string Marker = "\u0001";

    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var d in _tempDirs) try { Directory.Delete(d, recursive: true); } catch { }
    }

    private string CreateRepo(bool withGitDir = true)
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-hotspot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        if (withGitDir)
            Directory.CreateDirectory(Path.Combine(root, ".git"));
        _tempDirs.Add(root);
        return root;
    }

    private static ReviewContext Context(string root, params string[] changed) =>
        new() { RepoRoot = root, ChangedFiles = changed };

    private static GitRunResult Log(string text) => new(0, text);

    // The -z format: a commit marker item, then the paths, every item ended by a NUL; git puts one line feed before the first path.
    private static string Commit(params string[] files) => $"{Marker}\0\n" + string.Concat(files.Select(f => f + "\0"));

    [Fact]
    public void OneLogPassCountsEveryChangedFile()
    {
        var root = CreateRepo();
        // A path with a quote or a tab is read as it is, because -z stops git from quoting it.
        var log = Commit("src/a.cs", "src/b.cs") + Commit("src/a.cs") + Commit("src/a.cs", "src/c.cs", "src/not-changed.cs", "src/\"q\"\t.cs");
        var git = new FakeGitRunner(Log(log));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root, "src/a.cs", "src/b.cs", "src/c.cs"));

        Assert.Equal("Max file churn: src/a.cs (3 commits in 90 days).", result.Summary);
        Assert.Equal(1.0, result.Weight);
        Assert.Contains("-z", git.Calls[0]);
        Assert.Single(git.Calls);
        var call = git.Calls[0];
        Assert.Contains("log", call);
        Assert.Contains("--name-only", call);
        Assert.Contains("--no-renames", call);
        Assert.Contains("--max-count=20000", call);
        Assert.Contains(call, a => a.StartsWith("--since=", StringComparison.Ordinal));
        Assert.Contains("--format=%x01", call);
    }

    [Fact]
    public void ChurnAtTheThresholdProducesTheFinding()
    {
        var root = CreateRepo();
        var log = new StringBuilder();
        for (var i = 0; i < 10; i++)
            log.Append(Commit("src/hot.cs"));

        var result = new HotspotChurnAnalyzer(new FakeGitRunner(Log(log.ToString()))).Analyze(Context(root, "src/hot.cs", "src/cold.cs"));

        var finding = Assert.Single(result.Findings);
        Assert.Equal("PrRisk-HotspotChurn", finding.Id);
        Assert.Equal("src/hot.cs", finding.File);
        Assert.Equal(1.0, result.RawScore);
    }

    [Fact]
    public void FirstFileWinsATie()
    {
        var root = CreateRepo();
        var log = Commit("src/b.cs", "src/a.cs");

        var result = new HotspotChurnAnalyzer(new FakeGitRunner(Log(log))).Analyze(Context(root, "src/a.cs", "src/b.cs"));

        Assert.Equal("Max file churn: src/a.cs (1 commits in 90 days).", result.Summary);
    }

    [Fact]
    public void BackslashPathsInTheChangedListMatchGitPaths()
    {
        var root = CreateRepo();
        var log = Commit("src/a.cs") + Commit("src/a.cs");

        var result = new HotspotChurnAnalyzer(new FakeGitRunner(Log(log))).Analyze(Context(root, "src\\a.cs"));

        Assert.Equal("Max file churn: src\\a.cs (2 commits in 90 days).", result.Summary);
    }

    [Fact]
    public void TimeoutSkipsTheDimensionWithoutGatingOrScoring()
    {
        var root = CreateRepo();
        var git = new FakeGitRunner(new GitRunResult(-1, "", TimedOut: true));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root, "src/a.cs"));

        Assert.Equal("Hotspot churn skipped (timeout).", result.Summary);
        Assert.Equal("timeout", result.SkippedReason);
        Assert.Equal(1.0, result.Weight);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("PrRisk-DimensionSkipped", finding.Id);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Contains("Hotspot churn did not run (timeout)", finding.Message);
    }

    [Theory]
    [InlineData(0.9)]
    [InlineData(0.2)]
    public void ASkippedDimensionNeverLowersTheRiskScore(double otherScore)
    {
        var root = CreateRepo();
        var skipped = new HotspotChurnAnalyzer(new FakeGitRunner(new GitRunResult(-1, "", TimedOut: true))).Analyze(Context(root, "src/a.cs"));
        var other = new DimensionResult { Dimension = "Other", RawScore = otherScore, Weight = 1.0 };

        var withSkipped = RiskAggregator.Aggregate(new[] { other, skipped });
        var without = RiskAggregator.Aggregate(new[] { other });

        Assert.True(withSkipped.RiskScore >= without.RiskScore, $"{withSkipped.RiskScore} < {without.RiskScore}");
        Assert.Contains(withSkipped.Findings, f => f.Id == "PrRisk-DimensionSkipped");
    }

    [Fact]
    public void ASkippedDimensionKeepsTheRiskScoreFindingOfARiskyPullRequest()
    {
        var root = CreateRepo();
        var skipped = new HotspotChurnAnalyzer(new FakeGitRunner(new GitRunResult(-1, "", TimedOut: true))).Analyze(Context(root, "src/a.cs"));
        var risky = new DimensionResult { Dimension = "Risky", RawScore = 1.0, Weight = 1.0 };

        var result = RiskAggregator.Aggregate(new[] { risky, skipped }, riskScoreThreshold: 70);

        Assert.Equal(100, result.RiskScore);
        Assert.Contains(result.Findings, f => f.Id == "PrRisk-RiskScore");
    }

    [Fact]
    public void AGitFailureIsReportedWithoutSkippingTheDimension()
    {
        var root = CreateRepo();
        var git = new FakeGitRunner(new GitRunResult(128, ""));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root, "src/a.cs"));

        Assert.Equal("Max file churn: 0 commits in 90 days. Git history could not be read.", result.Summary);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public void ReachingTheCommitCapIsReported()
    {
        var root = CreateRepo();
        var log = Commit("src/a.cs") + Commit("src/a.cs") + Commit("src/a.cs");

        var result = new HotspotChurnAnalyzer(new FakeGitRunner(Log(log)), maxCommits: 3).Analyze(Context(root, "src/a.cs"));

        Assert.Equal(
            "Max file churn: src/a.cs (3 commits in 90 days). The log was capped at 3 commits, so churn counts are lower bounds.",
            result.Summary);
    }

    [Fact]
    public void TruncatedOutputDropsTheCutOffLastLine()
    {
        var root = CreateRepo();
        // The last line stopped in the middle of "src/a.cs"; as "src/a.c" it must not count for a file of that name.
        var log = Commit("src/a.cs") + $"{Marker}\0\nsrc/a.c";
        var git = new FakeGitRunner(new GitRunResult(0, log, Truncated: true));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root, "src/a.c", "src/a.cs"));

        Assert.Equal("Max file churn: src/a.cs (1 commits in 90 days). The log was capped at 20000 commits, so churn counts are lower bounds.", result.Summary);
    }

    [Fact]
    public void AShallowCheckoutIsReported()
    {
        var root = CreateRepo();
        File.WriteAllText(Path.Combine(root, ".git", "shallow"), "0123456789abcdef0123456789abcdef01234567\n");
        var log = Commit("src/a.cs");

        var result = new HotspotChurnAnalyzer(new FakeGitRunner(Log(log))).Analyze(Context(root, "src/a.cs"));

        Assert.Contains("The checkout is shallow", result.Summary);
        Assert.Equal(1.0, result.Weight);
    }

    [Fact]
    public void TheCommitCap_IsRecordedAsALimit()
    {
        var root = CreateRepo();
        var context = Context(root, "src/a.cs");
        var log = Commit("src/a.cs") + Commit("src/a.cs") + Commit("src/a.cs");

        new HotspotChurnAnalyzer(new FakeGitRunner(Log(log)), maxCommits: 3).Analyze(context);

        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("PrRisk.HotspotChurn", limit.Area);
        Assert.Equal("cap", limit.Kind);
        Assert.Equal(3, limit.Count);
        Assert.Contains("capped at 3 commits", limit.Detail);
    }

    [Fact]
    public void AShallowCheckout_IsRecordedAsATruncatedHistory()
    {
        var root = CreateRepo();
        File.WriteAllText(Path.Combine(root, ".git", "shallow"), "0123456789abcdef0123456789abcdef01234567\n");
        var context = Context(root, "src/a.cs");

        new HotspotChurnAnalyzer(new FakeGitRunner(Log(Commit("src/a.cs")))).Analyze(context);

        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("PrRisk.HotspotChurn", limit.Area);
        Assert.Equal("truncated", limit.Kind);
        Assert.Contains("shallow", limit.Detail);
    }

    [Fact]
    public void AGitLogThatCannotBeRead_IsRecordedAsASkip()
    {
        var root = CreateRepo();
        var context = Context(root, "src/a.cs");

        new HotspotChurnAnalyzer(new FakeGitRunner(new GitRunResult(128, ""))).Analyze(context);

        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("skip", limit.Kind);
        Assert.Contains("could not be read", limit.Detail);
    }

    [Fact]
    public void AHistoryThatIsNeitherCappedNorShallow_RecordsNothing()
    {
        var root = CreateRepo();
        var context = Context(root, "src/a.cs");

        new HotspotChurnAnalyzer(new FakeGitRunner(Log(Commit("src/a.cs")))).Analyze(context);

        Assert.True(context.Limits.IsEmpty);
    }

    [Fact]
    public void NoGitDirectoryMeansNoGitCall()
    {
        var root = CreateRepo(withGitDir: false);
        var git = new FakeGitRunner(Log(""));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root, "src/a.cs"));

        Assert.Equal("Max file churn: 0 commits in 90 days.", result.Summary);
        Assert.Empty(git.Calls);
    }

    [Fact]
    public void NoChangedFilesMeansNoGitCall()
    {
        var root = CreateRepo();
        var git = new FakeGitRunner(Log(""));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root));

        Assert.Equal("Max file churn: 0 commits in 90 days.", result.Summary);
        Assert.Empty(git.Calls);
    }

    [Fact]
    public void TheGitTimeoutIsCappedByTheRunBudget()
    {
        var root = CreateRepo();
        var git = new FakeGitRunner(Log(""));
        var analyzer = new HotspotChurnAnalyzer(git);

        analyzer.Analyze(Context(root, "src/a.cs"));
        analyzer.Analyze(Context(root, "src/a.cs"), new AnalysisBudget(TimeSpan.FromSeconds(3)));

        Assert.Equal(HotspotChurnAnalyzer.DefaultGitTimeout, git.Timeouts[0]);
        Assert.InRange(git.Timeouts[1], TimeSpan.Zero, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void AnExhaustedRunBudgetSkipsTheDimensionWithoutRunningGit()
    {
        var root = CreateRepo();
        var git = new FakeGitRunner(Log(""));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root, "src/a.cs"), new AnalysisBudget(TimeSpan.Zero));

        Assert.Equal("Hotspot churn skipped (time budget).", result.Summary);
        Assert.Equal("time budget", result.SkippedReason);
        Assert.Empty(git.Calls);
    }

    [Fact]
    public void DocumentationAndConfigFilesAreNotCountedAndCannotBeTheHotspot()
    {
        var root = CreateRepo();
        var log = new StringBuilder();
        for (var i = 0; i < 12; i++)
            log.Append(Commit("README.md", "tsconfig.json", "docs/guide.md", "assets/logo.png", "src/a.cs"));
        var git = new FakeGitRunner(Log(log.ToString()));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root, "README.md", "tsconfig.json", "docs/guide.md", "assets/logo.png", "src/a.cs"));

        Assert.Equal(
            "Max file churn: src/a.cs (12 commits in 90 days). 4 changed file(s) skipped as documentation, config or binary.",
            result.Summary);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("src/a.cs", finding.File);
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData("azure-pipelines.yml")]
    [InlineData("k8s/base/deployment.yaml")]
    [InlineData("package.json")]
    [InlineData("src/Acme.Orders/Acme.Orders.csproj")]
    public void PipelineAndDependencyFilesStayCountedAndCanBeTheHotspot(string path)
    {
        var root = CreateRepo();
        var log = new StringBuilder();
        for (var i = 0; i < 10; i++)
            log.Append(Commit(path, "README.md"));

        var result = new HotspotChurnAnalyzer(new FakeGitRunner(Log(log.ToString()))).Analyze(Context(root, "README.md", path));

        Assert.Equal($"Max file churn: {path} (10 commits in 90 days). 1 changed file(s) skipped as documentation, config or binary.", result.Summary);
        var finding = Assert.Single(result.Findings);
        Assert.Equal(path, finding.File);
    }

    [Fact]
    public void AChangeOfDocumentationOnlyReadsNoHistoryAndRaisesNoHotspot()
    {
        var root = CreateRepo();
        var log = new StringBuilder();
        for (var i = 0; i < 30; i++)
            log.Append(Commit("README.md", "yarn.lock"));
        var git = new FakeGitRunner(Log(log.ToString()));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root, "README.md", "yarn.lock"));

        Assert.Equal(
            "Max file churn: 0 commits in 90 days. 2 changed file(s) skipped as documentation, config or binary.",
            result.Summary);
        Assert.Equal(0.0, result.RawScore);
        Assert.Null(result.SkippedReason);
        Assert.Empty(result.Findings);
        Assert.Empty(git.Calls);
    }

    [Fact]
    public void TheSkippedFilesAreNamedWithoutAGitDirectory()
    {
        var root = CreateRepo(withGitDir: false);

        var result = new HotspotChurnAnalyzer(new FakeGitRunner(Log(""))).Analyze(Context(root, "README.md", "src/a.cs"));

        Assert.Equal("Max file churn: 0 commits in 90 days. 1 changed file(s) skipped as documentation, config or binary.", result.Summary);
    }

    [Fact]
    public void ASourceChangeNamesNoSkippedFiles()
    {
        var root = CreateRepo();

        var result = new HotspotChurnAnalyzer(new FakeGitRunner(Log(Commit("src/a.cs")))).Analyze(Context(root, "src/a.cs"));

        Assert.DoesNotContain("skipped", result.Summary);
    }

    [RealGitOnUnixFact]
    public void TheRealRunnerReadsGitOutput()
    {
        var result = new ProcessGitRunner().Run(Path.GetTempPath(), new[] { "--version" }, TimeSpan.FromSeconds(30));

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.StartsWith("git version", result.StandardOutput);
    }

    [RealGitOnUnixFact]
    public void TheRealRunnerStopsGitAtTheTimeout()
    {
        // A shell alias that sleeps keeps git, its child process and the output pipe open well past the timeout.
        var clock = Stopwatch.StartNew();
        var result = new ProcessGitRunner().Run(
            Path.GetTempPath(),
            new[] { "-c", "alias.eipsleep=!sleep 60", "eipsleep" },
            TimeSpan.FromMilliseconds(500));
        clock.Stop();

        Assert.True(result.TimedOut);
        Assert.Empty(result.StandardOutput);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"the call took {clock.Elapsed.TotalSeconds:0.0} s");
    }
}
