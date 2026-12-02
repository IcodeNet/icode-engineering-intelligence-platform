using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.AstMetrics;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Skills;

public sealed class PrRiskSkill : IReviewSkill
{
    public string Name => "PrRisk";
    public string Version => "2.0";

    private static readonly IDimensionAnalyzer[] Analyzers =
    [
        new FilesTouchedAnalyzer(),
        new ComponentComplexityAnalyzer(),
        new ConditionalLogicAnalyzer(),
        new BranchingLogicAnalyzer(),
        new CyclomaticComplexityAnalyzer(),
        new DataApiDependencyAnalyzer(),
        new TestImpactAnalyzer(),
        new RiskUnknownsAnalyzer(),
        new NestingDepthAnalyzer(),
        new CognitiveComplexityAnalyzer(),
        new OwnershipDispersionAnalyzer(),
        new BlastRadiusAnalyzer(),
        new HotspotChurnAnalyzer(),
        new InterfaceChangeRiskAnalyzer(),
    ];

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadPrRisk(context.PolicyPath);
        if (!config.Enabled)
            return [];

        // AstMetricsCache keeps its state per thread ([ThreadStatic]): Initialize, every analyzer and Reset must run on this one thread.
        // Evaluate must stay synchronous. An await between them can resume on another pool thread, which would see an empty cache and silently report no function findings.
        AstMetricsCache.Initialize(context);

        bool IsEnabled(string dimension) =>
            !config.DimensionAnalyzersEnabled.TryGetValue(dimension, out var isOn) || isOn;

        var budget = AnalysisBudget.FromSeconds(config.TimeBudgetSeconds);
        IReadOnlyList<DimensionResult> dimensionResults;
        IReadOnlyList<Finding> functionFindings = [];
        try
        {
            dimensionResults = RunAnalyzers(Analyzers, context, config, budget);

            // One finding for each function that is over a per-function limit, listing every metric that is over: the complexity dimensions report no function findings of their own.
            if (AstMetricsCache.HasMetrics)
                functionFindings = AstFindingBuilder.BuildFunctionFindings(AstMetricsCache.Metrics, config, IsEnabled, context.Limits);
        }
        finally
        {
            AstMetricsCache.Reset();
        }

        var aggregated = RiskAggregator.Aggregate(dimensionResults, config.WarnIfRiskScoreOver, functionFindings);

        LastAggregatedResult = aggregated;

        return aggregated.Findings.ToList();
    }

    /// <summary>
    /// Runs the enabled analyzers in order. An analyzer that spends real time (<see cref="IBudgetedDimensionAnalyzer"/>) gets
    /// the run budget and reports itself skipped when the budget is already used up; the other analyzers always run.
    /// </summary>
    internal static IReadOnlyList<DimensionResult> RunAnalyzers(
        IEnumerable<IDimensionAnalyzer> analyzers, ReviewContext context, PrRiskConfig config, AnalysisBudget budget)
    {
        var results = new List<DimensionResult>();
        foreach (var analyzer in analyzers)
        {
            if (config.DimensionAnalyzersEnabled.Count > 0 && config.DimensionAnalyzersEnabled.TryGetValue(analyzer.Name, out var dimOn) && !dimOn)
                continue;
            try
            {
                var result = analyzer is IBudgetedDimensionAnalyzer budgeted
                    ? budgeted.Analyze(context, budget)
                    : analyzer.Analyze(context);
                results.Add(result);
                RecordSkippedDimension(context, result);
            }
            catch
            {
                results.Add(new DimensionResult
                {
                    Dimension = analyzer.Name,
                    Summary = "Analyzer failed."
                });
            }
        }
        return results;
    }

    /// <summary>
    /// Records a dimension that did not run on <see cref="ReviewContext.Limits"/>: a git call that timed out is a <see cref="AnalysisLimitKinds.Timeout"/>,
    /// any other reason (the run budget used up) is a <see cref="AnalysisLimitKinds.Skip"/>.
    /// </summary>
    private static void RecordSkippedDimension(ReviewContext context, DimensionResult result)
    {
        if (string.IsNullOrEmpty(result.SkippedReason))
            return;
        var kind = string.Equals(result.SkippedReason, "timeout", StringComparison.Ordinal) ? AnalysisLimitKinds.Timeout : AnalysisLimitKinds.Skip;
        context.Limits.Record(
            $"PrRisk.{result.Dimension}",
            kind,
            $"The {result.Dimension} dimension did not run ({result.SkippedReason}); the risk score counts it as unknown, not as zero. Raise prRisk.timeBudgetSeconds or review a smaller change.");
    }

    /// <summary>
    /// After Evaluate, holds the full aggregated result for downstream consumers
    /// (PrRiskMetricsBuilder, artifact writers) without re-running analysis.
    /// </summary>
    public AggregatedRiskResult? LastAggregatedResult { get; private set; }
}
