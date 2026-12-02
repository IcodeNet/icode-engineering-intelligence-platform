using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.AstMetrics;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

public sealed class ConditionalLogicAnalyzer : IDimensionAnalyzer
{
    public string Name => "ConditionalLogic";

    public DimensionResult Analyze(ReviewContext context)
    {
        var config = LoadConfig(context);
        var threshold = config.WarnIfConditionalLogicOver;

        if (AstMetricsCache.HasMetrics)
        {
            var total = AstMetricsCache.TotalConditionals;
            var rawScore = NormalizeToUnit(total, threshold);
            // A finding exists only for a function whose own count is over the per-function limit; the PR total scores the dimension and appears in the summary.
            var limit = config.WarnIfFunctionConditionalOver;
            var offenders = AstFindingBuilder.Offenders(AstMetricsCache.Metrics, f => f.ConditionalCount, limit);
            return new DimensionResult
            {
                Dimension = Name, RawScore = rawScore, Weight = config.Weights.ConditionalLogic,
                Level = DeriveLevel(rawScore),
                Summary = AstFindingBuilder.BuildSummary(
                    $"{total} conditional(s) in total (AST, scored against {threshold}).", offenders, f => f.ConditionalCount, limit),
                Findings = AstFindingBuilder.BuildFindings(
                    "PrRisk-ConditionalLogic", offenders, f => f.ConditionalCount, limit, "{0} conditional(s)")
            };
        }

        var (conditionalCount, _, _, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(context.UnifiedDiff);
        var rs = NormalizeToUnit(conditionalCount, threshold);
        var level = DeriveLevel(rs);
        var f2 = new List<Finding>();
        var topFiles = CyclomaticComplexityAnalyzer.GetTopContributors(contributions, c => c.Conditional, maxFiles: 3);
        if (conditionalCount > threshold)
        {
            foreach (var (file, line, contribution) in topFiles)
                f2.Add(new Finding { Id = "PrRisk-ConditionalLogic", Severity = Severity.Minor, Rule = "PrRisk",
                    Message = $"Conditional logic additions are high ({conditionalCount}); threshold is {threshold}. This file contributes {contribution} conditional(s).",
                    File = file, Line = line > 0 ? line : null, Category = "Risk",
                    Suggestion = "Add/expand tests for condition branches and edge-case inputs.", Confidence = 0.6,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-ConditionalLogic") });
            if (topFiles.Count == 0) f2.Add(MakeFallback(conditionalCount, threshold));
        }
        return new DimensionResult
        {
            Dimension = Name, RawScore = rs, Weight = config.Weights.ConditionalLogic, Level = level,
            Summary = CyclomaticComplexityAnalyzer.BuildLocationSummary($"{conditionalCount} conditional logic addition(s) detected (proxy).", topFiles),
            Findings = f2
        };
    }

    private static Finding MakeFallback(int value, int threshold) => new()
    {
        Id = "PrRisk-ConditionalLogic", Severity = Severity.Minor, Rule = "PrRisk",
        Message = $"Conditional logic additions are high ({value}); threshold is {threshold}.",
        File = "", Category = "Risk",
        Suggestion = "Add/expand tests for condition branches and edge-case inputs.", Confidence = 0.6,
        RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-ConditionalLogic")
    };

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
