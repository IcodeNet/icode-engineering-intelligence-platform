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

    [Fact]
    public void OneLogPassCountsEveryChangedFile()
    {
        var root = CreateRepo();
        // The marker line starts a commit; git prints a blank line after it, and the parser also accepts none.
        var log = $"{Marker}\n\nsrc/a.cs\nsrc/b.cs\n{Marker}\nsrc/a.cs\n{Marker}\r\n\r\nsrc/a.cs\r\nsrc/c.cs\r\nsrc/not-changed.cs\r\n";
        var git = new FakeGitRunner(Log(log));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root, "src/a.cs", "src/b.cs", "src/c.cs"));

        Assert.Equal("Max file churn: src/a.cs (3 commits in 90 days).", result.Summary);
        Assert.Equal(1.0, result.Weight);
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
            log.Append(Marker).Append("\n\nsrc/hot.cs\n");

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
        var log = $"{Marker}\n\nsrc/b.cs\nsrc/a.cs\n";

        var result = new HotspotChurnAnalyzer(new FakeGitRunner(Log(log))).Analyze(Context(root, "src/a.cs", "src/b.cs"));

        Assert.Equal("Max file churn: src/a.cs (1 commits in 90 days).", result.Summary);
    }

    [Fact]
    public void BackslashPathsInTheChangedListMatchGitPaths()
    {
        var root = CreateRepo();
        var log = $"{Marker}\n\nsrc/a.cs\n{Marker}\n\nsrc/a.cs\n";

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
        Assert.Equal(0.0, result.Weight);
        Assert.Equal(0.0, result.RawScore);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public void ASkippedDimensionDoesNotMoveTheRiskScore()
    {
        var root = CreateRepo();
        var skipped = new HotspotChurnAnalyzer(new FakeGitRunner(new GitRunResult(-1, "", TimedOut: true))).Analyze(Context(root, "src/a.cs"));
        var other = new DimensionResult { Dimension = "Other", RawScore = 0.8, Weight = 1.0 };

        var withSkipped = RiskAggregator.Aggregate(new[] { other, skipped });
        var without = RiskAggregator.Aggregate(new[] { other });

        Assert.Equal(without.RiskScore, withSkipped.RiskScore);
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
        var log = $"{Marker}\n\nsrc/a.cs\n{Marker}\n\nsrc/a.cs\n{Marker}\n\nsrc/a.cs\n";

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
        var log = $"{Marker}\n\nsrc/a.cs\n{Marker}\n\nsrc/a.c";
        var git = new FakeGitRunner(new GitRunResult(0, log, Truncated: true));

        var result = new HotspotChurnAnalyzer(git).Analyze(Context(root, "src/a.c", "src/a.cs"));

        Assert.Equal("Max file churn: src/a.cs (1 commits in 90 days). The log was capped at 20000 commits, so churn counts are lower bounds.", result.Summary);
    }

    [Fact]
    public void AShallowCheckoutIsReported()
    {
        var root = CreateRepo();
        File.WriteAllText(Path.Combine(root, ".git", "shallow"), "0123456789abcdef0123456789abcdef01234567\n");
        var log = $"{Marker}\n\nsrc/a.cs\n";

        var result = new HotspotChurnAnalyzer(new FakeGitRunner(Log(log))).Analyze(Context(root, "src/a.cs"));

        Assert.Contains("The checkout is shallow", result.Summary);
        Assert.Equal(1.0, result.Weight);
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
        Assert.Equal(0.0, result.Weight);
        Assert.Empty(git.Calls);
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
