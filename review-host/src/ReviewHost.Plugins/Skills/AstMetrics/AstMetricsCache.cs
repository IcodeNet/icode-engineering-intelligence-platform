using ReviewHost.Contracts;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Caches AST-based function metrics for the current review run.
/// <see cref="PrRiskSkill"/> resets this before running dimension analyzers and clears it afterwards;
/// each analyzer reads from the shared cache. A review run evaluates PrRisk on one thread from start to end,
/// so the state is kept per thread: two runs in one process (parallel tests) never read each other's metrics.
/// </summary>
internal static class AstMetricsCache
{
    [ThreadStatic] private static IReadOnlyList<FunctionMetrics>? _metrics;
    [ThreadStatic] private static bool _initialized;

    /// <summary>Forgets the metrics of the run that just ended on this thread.</summary>
    public static void Reset()
    {
        _metrics = null;
        _initialized = false;
    }

    /// <summary>
    /// Pre-compute AST metrics for all supported changed files. Called once per review run.
    /// </summary>
    public static void Initialize(ReviewContext context)
    {
        _initialized = false;
        _metrics = Array.Empty<FunctionMetrics>();

        if (!AstMetricsService.CanAnalyze(context.RepoRoot, context.ChangedFiles))
        {
            _initialized = true;
            return;
        }

        try
        {
            using var service = new AstMetricsService();
            _metrics = service.AnalyzeChangedFunctions(context.RepoRoot, context.ChangedFiles, context.UnifiedDiff, context.ReadSkips, context.Limits);
        }
        catch
        {
            _metrics = Array.Empty<FunctionMetrics>();
        }

        _initialized = true;
    }

    /// <summary>True when AST produced at least one function metric.</summary>
    public static bool HasMetrics => _initialized && Metrics.Count > 0;

    /// <summary>All function metrics from the current run.</summary>
    public static IReadOnlyList<FunctionMetrics> Metrics => _metrics ?? Array.Empty<FunctionMetrics>();

    /// <summary>Total cyclomatic complexity across all touched functions.</summary>
    public static int TotalCyclomaticComplexity => Metrics.Sum(f => f.CyclomaticComplexity);

    /// <summary>Total cognitive complexity across all touched functions.</summary>
    public static int TotalCognitiveComplexity => Metrics.Sum(f => f.CognitiveComplexity);

    /// <summary>Maximum nesting depth across all touched functions.</summary>
    public static int MaxNestingDepth => Metrics.Count > 0 ? Metrics.Max(f => f.MaxNestingDepth) : 0;

    /// <summary>Total conditional count across all touched functions.</summary>
    public static int TotalConditionals => Metrics.Sum(f => f.ConditionalCount);

    /// <summary>Total branching count across all touched functions.</summary>
    public static int TotalBranching => Metrics.Sum(f => f.BranchingCount);
}
