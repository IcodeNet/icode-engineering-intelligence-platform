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

        AstMetricsCache.Initialize(context);

        var dimensionResults = new List<DimensionResult>();
        try
        {
            foreach (var analyzer in Analyzers)
            {
                if (config.DimensionAnalyzersEnabled.Count > 0 && config.DimensionAnalyzersEnabled.TryGetValue(analyzer.Name, out var dimOn) && !dimOn)
                    continue;
                try
                {
                    dimensionResults.Add(analyzer.Analyze(context));
                }
                catch
                {
                    dimensionResults.Add(new DimensionResult
                    {
                        Dimension = analyzer.Name,
                        Summary = "Analyzer failed."
                    });
                }
            }
        }
        finally
        {
            AstMetricsCache.Reset();
        }

        var aggregated = RiskAggregator.Aggregate(dimensionResults, config.WarnIfRiskScoreOver);

        LastAggregatedResult = aggregated;

        return aggregated.Findings.ToList();
    }

    /// <summary>
    /// After Evaluate, holds the full aggregated result for downstream consumers
    /// (PrRiskMetricsBuilder, artifact writers) without re-running analysis.
    /// </summary>
    public AggregatedRiskResult? LastAggregatedResult { get; private set; }
}
