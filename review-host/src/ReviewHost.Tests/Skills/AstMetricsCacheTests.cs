using ReviewHost.Contracts;
using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// <see cref="AstMetricsCache"/> keeps its state per thread. PrRisk relies on that: it initialises, reads and resets the cache on one thread, so it must stay synchronous.
/// </summary>
public class AstMetricsCacheTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        AstMetricsCache.Reset();
        foreach (var d in _tempDirs) try { Directory.Delete(d, recursive: true); } catch { }
    }

    private ReviewContext ContextWithFunctions(params string[] names)
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-ast-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        _tempDirs.Add(root);
        var code = string.Join("\n", names.Select(n => $"function {n}(value: number): number {{\n  if (value > 0) {{ return 1; }}\n  return 0;\n}}\n"));
        File.WriteAllText(Path.Combine(root, "src", "rules.ts"), code);
        return new ReviewContext { RepoRoot = root, ChangedFiles = new[] { "src/rules.ts" } };
    }

    [Fact]
    public void State_IsIsolatedPerThread()
    {
        var mine = ContextWithFunctions("alpha");
        var theirs = ContextWithFunctions("beta", "gamma");
        AstMetricsCache.Initialize(mine);
        Assert.Single(AstMetricsCache.Metrics);

        var seenByOtherThread = new List<int>();
        var other = new Thread(() =>
        {
            seenByOtherThread.Add(AstMetricsCache.Metrics.Count);
            AstMetricsCache.Initialize(theirs);
            seenByOtherThread.Add(AstMetricsCache.Metrics.Count);
            AstMetricsCache.Reset();
            seenByOtherThread.Add(AstMetricsCache.Metrics.Count);
        });
        other.Start();
        other.Join();

        // The other thread saw nothing of this thread's metrics, and its Initialize and Reset left this thread's metrics alone.
        Assert.Equal(new[] { 0, 2, 0 }, seenByOtherThread.ToArray());
        Assert.Single(AstMetricsCache.Metrics);
        Assert.True(AstMetricsCache.HasMetrics);
    }

    [Fact]
    public void Reset_ForgetsTheMetricsOfThisThread()
    {
        AstMetricsCache.Initialize(ContextWithFunctions("alpha"));
        Assert.True(AstMetricsCache.HasMetrics);

        AstMetricsCache.Reset();

        Assert.False(AstMetricsCache.HasMetrics);
        Assert.Empty(AstMetricsCache.Metrics);
    }
}
