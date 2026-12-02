using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.AstMetrics;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

public sealed class BranchingLogicAnalyzer : IDimensionAnalyzer
{
    public string Name => "BranchingLogic";

    public DimensionResult Analyze(ReviewContext context)
    {
        var config = LoadConfig(context);
        var threshold = config.WarnIfBranchingLogicOver;

        if (AstMetricsCache.HasMetrics)
        {
            var total = AstMetricsCache.TotalBranching;
            var rawScore = NormalizeToUnit(total, threshold);
            // A finding exists only for a function whose own count is over the per-function limit; the PR total scores the dimension and appears in the summary.
            var limit = config.WarnIfFunctionBranchingOver;
            var offenders = AstFindingBuilder.Offenders(AstMetricsCache.Metrics, f => f.BranchingCount, limit);
            return new DimensionResult
            {
                Dimension = Name, RawScore = rawScore, Weight = config.Weights.BranchingLogic,
                Level = DeriveLevel(rawScore),
                Summary = AstFindingBuilder.BuildSummary(
                    $"{total} branch(es) in total (AST, scored against {threshold}).", offenders, f => f.BranchingCount, limit),
                Findings = AstFindingBuilder.BuildFindings(
                    "PrRisk-BranchingLogic", offenders, f => f.BranchingCount, limit, "{0} branch(es)",
                    "Prioritize branch-coverage tests for newly introduced execution paths.")
            };
        }

        var (_, branchingCount, _, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(context.UnifiedDiff);
        var rs = NormalizeToUnit(branchingCount, threshold);
        var level = DeriveLevel(rs);
        var f2 = new List<Finding>();
        var topFiles = CyclomaticComplexityAnalyzer.GetTopContributors(contributions, c => c.Branching, maxFiles: 3);
        if (branchingCount > threshold)
        {
            foreach (var (file, line, contribution) in topFiles)
                f2.Add(new Finding { Id = "PrRisk-BranchingLogic", Severity = Severity.Minor, Rule = "PrRisk",
                    Message = $"Branching logic additions are high ({branchingCount}); threshold is {threshold}. This file contributes {contribution} branch(es).",
                    File = file, Line = line > 0 ? line : null, Category = "Risk",
                    Suggestion = "Prioritize branch-coverage tests for newly introduced execution paths.", Confidence = 0.6,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-BranchingLogic") });
            if (topFiles.Count == 0) f2.Add(MakeFallback(branchingCount, threshold));
        }
        return new DimensionResult
        {
            Dimension = Name, RawScore = rs, Weight = config.Weights.BranchingLogic, Level = level,
            Summary = CyclomaticComplexityAnalyzer.BuildLocationSummary($"{branchingCount} branching logic addition(s) detected (proxy).", topFiles),
            Findings = f2
        };
    }

    private static Finding MakeFallback(int value, int threshold) => new()
    {
        Id = "PrRisk-BranchingLogic", Severity = Severity.Minor, Rule = "PrRisk",
        Message = $"Branching logic additions are high ({value}); threshold is {threshold}.",
        File = "", Category = "Risk",
        Suggestion = "Prioritize branch-coverage tests for newly introduced execution paths.", Confidence = 0.6,
        RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-BranchingLogic")
    };

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
