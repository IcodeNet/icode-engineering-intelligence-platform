using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

public class PrRiskTimeBudgetTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try
            {
                if (Directory.Exists(p)) Directory.Delete(p, recursive: true);
                else File.Delete(p);
            }
            catch { }
        }
    }

    private string WritePolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-budget-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    private string CreateRepo()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-budget-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        _tempPaths.Add(root);
        return root;
    }

    private sealed class CountingAnalyzer : IDimensionAnalyzer
    {
        public string Name => "Counting";
        public int Runs { get; private set; }

        public DimensionResult Analyze(ReviewContext context)
        {
            Runs++;
            return new DimensionResult { Dimension = Name, Summary = "ran" };
        }
    }

    [Fact]
    public void TimeBudgetDefaultsToTwentyFiveSeconds()
    {
        var path = WritePolicy("prRisk:\n  enabled: true\n");

        Assert.Equal(25, PolicyLoader.LoadPrRisk(path).TimeBudgetSeconds);
        Assert.Equal(25, new PrRiskConfig().TimeBudgetSeconds);
    }

    [Theory]
    [InlineData("5", 5)]
    [InlineData("0", 0)]
    public void TimeBudgetIsReadFromThePolicy(string value, int expected)
    {
        var path = WritePolicy($"prRisk:\n  timeBudgetSeconds: {value}\n");

        Assert.Equal(expected, PolicyLoader.LoadPrRisk(path).TimeBudgetSeconds);
    }

    [Fact]
    public void ABudgetOfZeroOrLessHasNoLimit()
    {
        Assert.False(AnalysisBudget.FromSeconds(0).IsExhausted);
        Assert.False(AnalysisBudget.FromSeconds(-1).IsExhausted);
        Assert.False(AnalysisBudget.Unlimited().IsExhausted);
        Assert.Equal(TimeSpan.FromSeconds(20), AnalysisBudget.FromSeconds(0).RemainingUpTo(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void ABudgetReportsWhatIsLeftAndWhenItIsUsedUp()
    {
        var budget = AnalysisBudget.FromSeconds(120);

        Assert.False(budget.IsExhausted);
        Assert.Equal(TimeSpan.FromSeconds(10), budget.RemainingUpTo(TimeSpan.FromSeconds(10)));
        Assert.InRange(budget.RemainingUpTo(TimeSpan.FromHours(1)), TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(120));

        var spent = new AnalysisBudget(TimeSpan.Zero);
        Assert.True(spent.IsExhausted);
        Assert.Equal(TimeSpan.Zero, spent.RemainingUpTo(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void WhenTheBudgetIsUsedUpOnlyTheCostlyAnalyzersAreSkipped()
    {
        var root = CreateRepo();
        File.WriteAllText(Path.Combine(root, "checkout.ts"), "import { x } from './acme-orders-web';\n");
        var git = new FakeGitRunner(new GitRunResult(0, ""));
        var counting = new CountingAnalyzer();
        var analyzers = new IDimensionAnalyzer[] { counting, new BlastRadiusAnalyzer(), new HotspotChurnAnalyzer(git) };
        var context = new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/acme-orders-web.ts" } };

        var results = PrRiskSkill.RunAnalyzers(analyzers, context, new PrRiskConfig(), new AnalysisBudget(TimeSpan.Zero));

        Assert.Equal(3, results.Count);
        Assert.Equal(1, counting.Runs);
        Assert.Equal("ran", results[0].Summary);
        Assert.Equal("Blast radius skipped (time budget).", results[1].Summary);
        Assert.Equal("Hotspot churn skipped (time budget).", results[2].Summary);
        Assert.Empty(git.Calls);
        Assert.All(results.Skip(1), r => Assert.Equal("PrRisk-DimensionSkipped", Assert.Single(r.Findings).Id));
        Assert.All(results.Skip(1), r => Assert.NotNull(r.SkippedReason));
    }

    [Fact]
    public void ADimensionSkippedForTheTimeBudget_IsRecordedAsALimit()
    {
        var root = CreateRepo();
        var git = new FakeGitRunner(new GitRunResult(0, ""));
        var analyzers = new IDimensionAnalyzer[] { new BlastRadiusAnalyzer(), new HotspotChurnAnalyzer(git) };
        var context = new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/acme-orders-web.ts" } };

        PrRiskSkill.RunAnalyzers(analyzers, context, new PrRiskConfig(), new AnalysisBudget(TimeSpan.Zero));

        var limits = context.Limits.Snapshot();
        Assert.Equal(new[] { "PrRisk.BlastRadius", "PrRisk.HotspotChurn" }, limits.Select(l => l.Area).ToArray());
        Assert.All(limits, l => Assert.Equal("skip", l.Kind));
        Assert.All(limits, l => Assert.Contains("(time budget)", l.Detail));
        Assert.All(limits, l => Assert.Contains("prRisk.timeBudgetSeconds", l.Detail));
    }

    [Fact]
    public void AGitCallThatTimesOut_IsRecordedAsATimeout_AndTheOtherDimensionsAreNot()
    {
        var root = CreateRepo();
        File.WriteAllText(Path.Combine(root, "checkout.ts"), "import { x } from './acme-orders-web';\n");
        var git = new FakeGitRunner(new GitRunResult(-1, "", TimedOut: true));
        var counting = new CountingAnalyzer();
        var analyzers = new IDimensionAnalyzer[] { counting, new BlastRadiusAnalyzer(), new HotspotChurnAnalyzer(git) };
        var context = new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/acme-orders-web.ts" } };

        PrRiskSkill.RunAnalyzers(analyzers, context, new PrRiskConfig(), AnalysisBudget.FromSeconds(60));

        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("PrRisk.HotspotChurn", limit.Area);
        Assert.Equal("timeout", limit.Kind);
        Assert.Contains("(timeout)", limit.Detail);
    }

    [Fact]
    public void WhileTheBudgetHoldsTheCostlyAnalyzersRun()
    {
        var root = CreateRepo();
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "checkout.ts"), "import { x } from './acme-orders-web';\n");
        var git = new FakeGitRunner(new GitRunResult(0, ""));
        var analyzers = new IDimensionAnalyzer[] { new BlastRadiusAnalyzer(), new HotspotChurnAnalyzer(git) };
        var context = new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/acme-orders-web.ts" } };

        var results = PrRiskSkill.RunAnalyzers(analyzers, context, new PrRiskConfig(), AnalysisBudget.FromSeconds(60));

        Assert.Equal("~1 downstream importer(s) of changed modules.", results[0].Summary);
        Assert.Equal("Max file churn: 0 commits in 90 days.", results[1].Summary);
        Assert.Single(git.Calls);
        Assert.True(context.Limits.IsEmpty);
    }

    [Fact]
    public void ADisabledAnalyzerIsNotRunWhateverTheBudget()
    {
        var root = CreateRepo();
        var git = new FakeGitRunner(new GitRunResult(0, ""));
        var config = new PrRiskConfig
        {
            DimensionAnalyzersEnabled = new Dictionary<string, bool> { ["HotspotChurn"] = false }
        };

        var results = PrRiskSkill.RunAnalyzers(
            new IDimensionAnalyzer[] { new HotspotChurnAnalyzer(git) },
            new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/a.cs" } },
            config,
            AnalysisBudget.Unlimited());

        Assert.Empty(results);
        Assert.Empty(git.Calls);
    }
}
