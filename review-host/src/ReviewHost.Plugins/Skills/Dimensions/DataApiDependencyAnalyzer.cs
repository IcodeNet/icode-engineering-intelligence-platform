using ReviewHost.Contracts;
using ReviewHost.Core;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

public sealed class DataApiDependencyAnalyzer : IDimensionAnalyzer
{
    public string Name => "DataApiDependency";

    public DimensionResult Analyze(ReviewContext context)
    {
        var config = LoadConfig(context);
        var normalizedPaths = context.ChangedFiles.Select(NormalizePath).ToList();
        var apiFiles = normalizedPaths.Count(p => MatchesAnyIndicator(p, config.ApiPathIndicators));
        var threshold = config.WarnIfDataApiDependencyFilesOver;
        var rawScore = NormalizeToUnit(apiFiles, threshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (apiFiles > threshold)
        {
            findings.Add(new Finding
            {
                Id = "PrRisk-DataApiDependency",
                Severity = Severity.Minor,
                Rule = "PrRisk",
                Message = $"PR touches {apiFiles} data/API dependency file(s); threshold is {threshold}.",
                File = "",
                Category = "Risk",
                Suggestion = "Validate API contracts, boundary assumptions, and integration tests for data flow changes.",
                Confidence = 0.85,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-DataApiDependency")
            });
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = config.Weights.DataApiDependency,
            Level = level,
            Summary = $"{apiFiles} data/API dependency file(s) touched.",
            Findings = findings
        };
    }

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
