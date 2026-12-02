using System.Diagnostics;
using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;
using ReviewHost.Skills.Dimensions;
using Xunit.Abstractions;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// Synthetic large inputs for the two analyzers that scale with the repository: 2,000 changed files, a 20,000-commit log and a
/// tree of several thousand source files. The bounds are generous (the work takes well under a second on a laptop), so they
/// catch a return of per-file processes or a per-file alternation regex without making a slow runner flaky. No test uses a
/// real repository or the network; the history comes from a fake git runner.
/// </summary>
public class PrRiskPerformanceTests : IDisposable
{
    private const int ChangedFileCount = 2000;
    private const int CommitCount = 20000;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly ITestOutputHelper _output;
    private readonly List<string> _tempDirs = new();

    public PrRiskPerformanceTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        foreach (var d in _tempDirs) try { Directory.Delete(d, recursive: true); } catch { }
    }

    private string CreateRoot(bool withGitDir)
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-perf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        if (withGitDir)
            Directory.CreateDirectory(Path.Combine(root, ".git"));
        _tempDirs.Add(root);
        return root;
    }

    private static string[] ChangedFiles() =>
        Enumerable.Range(0, ChangedFileCount).Select(i => $"src/pkg{i}/mod{i}.cs").ToArray();

    /// <summary>
    /// A 20,000-commit log. Commit k touches changed file k mod 2000, one file that is not part of the change and a document;
    /// every fourth commit that is not a multiple of 2000 also touches <c>src/pkg0/mod0.cs</c>.
    /// So <c>src/pkg0/mod0.cs</c> is in 10 + (5000 - 10) = 5000 commits and every other changed file in 10.
    /// </summary>
    private static string SyntheticLog()
    {
        var log = new StringBuilder();
        for (var k = 0; k < CommitCount; k++)
        {
            log.Append("\u0001\0\n");
            var f = k % ChangedFileCount;
            log.Append("src/pkg").Append(f).Append("/mod").Append(f).Append(".cs\0");
            log.Append("src/other/x").Append(k).Append(".cs\0");
            log.Append("docs/readme").Append(k).Append(".md\0");
            if (k % 4 == 0 && f != 0)
                log.Append("src/pkg0/mod0.cs\0");
        }
        return log.ToString();
    }

    [Fact]
    public void HotspotReadsTheWholeHistoryOfAHugeChangeInOneGitCall()
    {
        var root = CreateRoot(withGitDir: true);
        var log = SyntheticLog();
        var git = new FakeGitRunner(new GitRunResult(0, log));
        var analyzer = new HotspotChurnAnalyzer(git, maxCommits: CommitCount + 1);

        var clock = Stopwatch.StartNew();
        var result = analyzer.Analyze(new ReviewContext { RepoRoot = root, ChangedFiles = ChangedFiles() });
        clock.Stop();
        _output.WriteLine($"Hotspot: {ChangedFileCount} changed files, {CommitCount} commits, {log.Length} characters of log in {clock.ElapsedMilliseconds} ms");

        Assert.Single(git.Calls);
        Assert.Equal("Max file churn: src/pkg0/mod0.cs (5000 commits in 90 days).", result.Summary);
        Assert.Single(result.Findings);
        Assert.True(clock.Elapsed < Bound, $"took {clock.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public void HotspotThatTimesOutSkipsTheDimensionAndTheRunContinues()
    {
        var root = CreateRoot(withGitDir: true);
        var git = new FakeGitRunner(new GitRunResult(-1, "", TimedOut: true));
        var analyzers = new IDimensionAnalyzer[] { new HotspotChurnAnalyzer(git), new BlastRadiusAnalyzer() };
        var context = new ReviewContext { RepoRoot = root, ChangedFiles = ChangedFiles() };

        var results = PrRiskSkill.RunAnalyzers(analyzers, context, new PrRiskConfig(), AnalysisBudget.Unlimited());

        Assert.Equal("Hotspot churn skipped (timeout).", results[0].Summary);
        Assert.Equal("timeout", results[0].SkippedReason);
        Assert.Equal("BlastRadius", results[1].Dimension);
        Assert.StartsWith("~0 downstream importer(s)", results[1].Summary);
    }

    [Fact]
    public void BlastRadiusScansAThousandsFileTreeAgainstTwoThousandChangedFiles()
    {
        var root = CreateRoot(withGitDir: false);
        const int importers = 60;
        const int others = 2940;
        for (var i = 0; i < importers; i++)
            WriteSource(root, $"app/importer{i}.ts", $"import {{ x }} from '../src/pkg{i * 7}/mod{i * 7}';\nexport const v{i} = x;\n");
        for (var i = 0; i < others; i++)
            WriteSource(root, $"lib/part{i % 30}/file{i}.ts", $"import {{ y }} from 'lodash';\nexport const w{i} = y;\n// mentions nothing that changed\n");

        var clock = Stopwatch.StartNew();
        var result = new BlastRadiusAnalyzer().Analyze(new ReviewContext { RepoRoot = root, ChangedFiles = ChangedFiles().Select(f => f.Replace(".cs", ".ts")).ToArray() });
        clock.Stop();
        _output.WriteLine($"BlastRadius: {ChangedFileCount} changed files, {importers + others} source files in {clock.ElapsedMilliseconds} ms");

        Assert.Equal($"~{importers} downstream importer(s) of changed modules.", result.Summary);
        Assert.True(clock.Elapsed < Bound, $"took {clock.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public void BlastRadiusStopsAtItsTimeBudgetOnALargeTree()
    {
        var root = CreateRoot(withGitDir: false);
        for (var i = 0; i < 500; i++)
            WriteSource(root, $"lib/file{i}.ts", "import { y } from 'lodash';\n");

        var clock = Stopwatch.StartNew();
        var result = new BlastRadiusAnalyzer(timeBudget: TimeSpan.Zero).Analyze(new ReviewContext { RepoRoot = root, ChangedFiles = ChangedFiles().Select(f => f.Replace(".cs", ".ts")).ToArray() });
        clock.Stop();

        Assert.Contains("The scan stopped at its time budget after 0 source file(s)", result.Summary);
        Assert.True(clock.Elapsed < Bound, $"took {clock.Elapsed.TotalSeconds:0.0} s");
    }

    private static void WriteSource(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
