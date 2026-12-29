using ReviewHost.Contracts;
using ReviewHost.Skills.Dimensions;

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

    /// <summary>
    /// The metrics of the touched functions in source files: functions in test files (<see cref="ReviewEffortEstimator.IsTest"/>) are left out.
    /// The PR totals and the PR maximum read these, so a pull request that is mostly tests does not score as complex code.
    /// The per-function findings and the dimension summaries' lists of functions over their limits still read <see cref="Metrics"/>, tests included.
    /// </summary>
    public static IReadOnlyList<FunctionMetrics> SourceMetrics => Metrics.Where(f => !ReviewEffortEstimator.IsTest(f.File)).ToList();

    /// <summary>How many touched functions are in test files and so left out of the PR totals.</summary>
    public static int TestFunctionsLeftOut => Metrics.Count(f => ReviewEffortEstimator.IsTest(f.File));

    /// <summary>
    /// The words of a dimension summary that say the total leaves the tests out: <c>3 test function(s) left out</c> when the change touches functions in test
    /// files, or <c>no test functions changed</c> when it touches none.
    /// </summary>
    public static string TestsLeftOutNote => TestFunctionsLeftOut is var n && n > 0 ? $"{n} test function(s) left out" : "no test functions changed";

    /// <summary>
    /// Total cyclomatic complexity across the touched functions in source files (tests left out). A nested lambda or callback adds only its
    /// decisions, not its base of 1 (<see cref="FunctionMetrics.CyclomaticInPrTotal"/>), so many trivial callbacks such as <c>x =&gt; x.Id</c> add nothing.
    /// </summary>
    public static int TotalCyclomaticComplexity => SourceMetrics.Sum(f => f.CyclomaticInPrTotal);

    /// <summary>Total cognitive complexity across the touched functions in source files (tests left out).</summary>
    public static int TotalCognitiveComplexity => SourceMetrics.Sum(f => f.CognitiveComplexity);

    /// <summary>Maximum nesting depth across the touched functions in source files (tests left out); 0 when there are none.</summary>
    public static int MaxNestingDepth => SourceMetrics is { Count: > 0 } source ? source.Max(f => f.MaxNestingDepth) : 0;

    /// <summary>Total conditional count across the touched functions in source files (tests left out).</summary>
    public static int TotalConditionals => SourceMetrics.Sum(f => f.ConditionalCount);

    /// <summary>Total branching count across the touched functions in source files (tests left out).</summary>
    public static int TotalBranching => SourceMetrics.Sum(f => f.BranchingCount);
}
