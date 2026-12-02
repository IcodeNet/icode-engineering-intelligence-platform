using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.AstMetrics;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

public sealed class CyclomaticComplexityAnalyzer : IDimensionAnalyzer
{
    public string Name => "CyclomaticComplexity";

    public DimensionResult Analyze(ReviewContext context)
    {
        var config = LoadConfig(context);
        var threshold = config.WarnIfCyclomaticComplexityOver;

        if (AstMetricsCache.HasMetrics)
            return AnalyzeWithAst(config, threshold);

        return AnalyzeWithRegex(context, config, threshold);
    }

    private static DimensionResult AnalyzeWithAst(PrRiskConfig config, int threshold)
    {
        var total = AstMetricsCache.TotalCyclomaticComplexity;
        var rawScore = NormalizeToUnit(total, threshold);
        var level = DeriveLevel(rawScore);
        // A finding exists only for a function whose own complexity is over the per-function limit; the PR total scores the dimension and appears in the summary.
        var limit = config.WarnIfFunctionCyclomaticOver;
        var offenders = AstFindingBuilder.Offenders(AstMetricsCache.Metrics, f => f.CyclomaticComplexity, limit);
        var findings = AstFindingBuilder.BuildFindings(
            "PrRisk-CyclomaticComplexity", offenders, f => f.CyclomaticComplexity, limit, "cyclomatic complexity {0}");
        var summary = AstFindingBuilder.BuildSummary(
            $"Cyclomatic complexity: PR total {total} (AST, scored against {threshold}).", offenders, f => f.CyclomaticComplexity, limit);

        return new DimensionResult
        {
            Dimension = "CyclomaticComplexity",
            RawScore = rawScore,
            Weight = config.Weights.CyclomaticComplexity,
            Level = level,
            Summary = summary,
            Findings = findings
        };
    }

    private static DimensionResult AnalyzeWithRegex(ReviewContext context, PrRiskConfig config, int threshold)
    {
        var (_, _, cyclomaticProxy, contributions) = ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(context.UnifiedDiff);
        var rawScore = NormalizeToUnit(cyclomaticProxy, threshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();
        var topFiles = GetTopContributors(contributions, c => c.Total, maxFiles: 3);

        if (cyclomaticProxy > threshold)
        {
            foreach (var (file, line, contribution) in topFiles)
            {
                findings.Add(new Finding
                {
                    Id = "PrRisk-CyclomaticComplexity",
                    Severity = Severity.Minor,
                    Rule = "PrRisk",
                    Message = $"Cyclomatic complexity proxy is high ({cyclomaticProxy}); threshold is {threshold}. " +
                              $"This file contributes {contribution} complexity signal(s).",
                    File = file,
                    Line = line > 0 ? line : null,
                    Category = "Risk",
                    Suggestion = "Consider reducing branching depth and introducing smaller functions with focused tests.",
                    Confidence = 0.6,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-CyclomaticComplexity")
                });
            }

            if (topFiles.Count == 0)
                findings.Add(FallbackFinding(cyclomaticProxy, threshold));
        }

        var summary = BuildLocationSummary($"Cyclomatic complexity proxy: {cyclomaticProxy} (proxy).", topFiles);

        return new DimensionResult
        {
            Dimension = "CyclomaticComplexity",
            RawScore = rawScore,
            Weight = config.Weights.CyclomaticComplexity,
            Level = level,
            Summary = summary,
            Findings = findings
        };
    }

    private static Finding FallbackFinding(int value, int threshold) => new()
    {
        Id = "PrRisk-CyclomaticComplexity",
        Severity = Severity.Minor,
        Rule = "PrRisk",
        Message = $"Cyclomatic complexity is high ({value}); threshold is {threshold}.",
        File = "",
        Category = "Risk",
        Suggestion = "Consider reducing branching depth and introducing smaller functions with focused tests.",
        Confidence = 0.6,
        RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-CyclomaticComplexity")
    };

    internal static List<(string File, int Line, int Contribution)> GetTopContributors(
        IReadOnlyList<ComponentComplexityAnalyzer.CyclomaticContribution> contributions,
        Func<ComponentComplexityAnalyzer.CyclomaticContribution, int> selector,
        int maxFiles = 3)
    {
        if (contributions.Count == 0)
            return [];

        return contributions
            .Where(c => selector(c) > 0)
            .GroupBy(c => c.File)
            .Select(g => (
                File: g.Key,
                Line: g.OrderByDescending(selector).ThenBy(x => x.Line).First().Line,
                Contribution: g.Sum(selector)))
            .OrderByDescending(x => x.Contribution)
            .Take(maxFiles)
            .ToList();
    }

    internal static string BuildLocationSummary(string baseSummary, List<(string File, int Line, int Contribution)> topFiles)
    {
        if (topFiles.Count == 0)
            return baseSummary;

        var fileRefs = topFiles.Select(f =>
        {
            var loc = f.Line > 0 ? $" (line {f.Line})" : "";
            return $"`{f.File}`{loc} ({f.Contribution})";
        });
        return $"{baseSummary} Top: {string.Join(", ", fileRefs)}.";
    }

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
