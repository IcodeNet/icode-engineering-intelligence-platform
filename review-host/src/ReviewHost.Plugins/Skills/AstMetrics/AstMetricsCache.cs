using ReviewHost.Contracts;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Caches AST-based function metrics for the current review run.
/// <see cref="PrRiskSkill"/> resets this before running dimension analyzers;
/// each analyzer reads from the shared cache.
/// </summary>
internal static class AstMetricsCache
{
    private static IReadOnlyList<FunctionMetrics> _metrics = Array.Empty<FunctionMetrics>();
    private static bool _initialized;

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
            _metrics = service.AnalyzeChangedFunctions(context.RepoRoot, context.ChangedFiles, context.UnifiedDiff, context.ReadSkips);
        }
        catch
        {
            _metrics = Array.Empty<FunctionMetrics>();
        }

        _initialized = true;
    }

    /// <summary>True when AST produced at least one function metric.</summary>
    public static bool HasMetrics => _initialized && _metrics.Count > 0;

    /// <summary>All function metrics from the current run.</summary>
    public static IReadOnlyList<FunctionMetrics> Metrics => _metrics;

    /// <summary>Total cyclomatic complexity across all touched functions.</summary>
    public static int TotalCyclomaticComplexity => _metrics.Sum(f => f.CyclomaticComplexity);

    /// <summary>Total cognitive complexity across all touched functions.</summary>
    public static int TotalCognitiveComplexity => _metrics.Sum(f => f.CognitiveComplexity);

    /// <summary>Maximum nesting depth across all touched functions.</summary>
    public static int MaxNestingDepth => _metrics.Count > 0 ? _metrics.Max(f => f.MaxNestingDepth) : 0;

    /// <summary>Total conditional count across all touched functions.</summary>
    public static int TotalConditionals => _metrics.Sum(f => f.ConditionalCount);

    /// <summary>Total branching count across all touched functions.</summary>
    public static int TotalBranching => _metrics.Sum(f => f.BranchingCount);

    /// <summary>Top N functions by the given metric selector, for use in findings and summaries.</summary>
    public static List<FunctionMetrics> TopBy(Func<FunctionMetrics, int> selector, int max = 3)
    {
        return _metrics
            .Where(f => selector(f) > 0)
            .OrderByDescending(selector)
            .Take(max)
            .ToList();
    }
}
