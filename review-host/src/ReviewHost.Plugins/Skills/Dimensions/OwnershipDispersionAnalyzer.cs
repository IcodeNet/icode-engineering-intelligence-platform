using ReviewHost.Contracts;
using ReviewHost.Core;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Measures how many distinct top-level directory areas are touched.
/// Cross-area PRs carry coordination overhead (CodeScene change coupling concept).
/// Uses CODEOWNERS if available, otherwise falls back to top-level directory count.
/// </summary>
public sealed class OwnershipDispersionAnalyzer : IDimensionAnalyzer
{
    public string Name => "OwnershipDispersion";

    private const int DefaultThreshold = 4;

    public DimensionResult Analyze(ReviewContext context)
    {
        var distinctAreas = CountDistinctOwnershipAreas(context);
        var rawScore = NormalizeToUnit(distinctAreas, DefaultThreshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (distinctAreas >= DefaultThreshold)
        {
            findings.Add(new Finding
            {
                Id = "PrRisk-OwnershipDispersion",
                Severity = Severity.Info,
                Rule = "PrRisk",
                Message = $"PR touches {distinctAreas} distinct ownership areas; threshold is {DefaultThreshold}.",
                File = "",
                Category = "Risk",
                Suggestion = "Consider whether cross-area changes can be split or need coordinated review from multiple owners.",
                Confidence = 0.7,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-OwnershipDispersion")
            });
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = 1.0,
            Level = level,
            Summary = $"{distinctAreas} distinct ownership area(s) touched.",
            Findings = findings
        };
    }

    private static int CountDistinctOwnershipAreas(ReviewContext context)
    {
        var routing = CodeownersParser.GetSuggestedReviewers(context.RepoRoot, context.ChangedFiles);
        if (routing.SuggestedReviewers.Count > 1)
            return routing.SuggestedReviewers.Count;

        var topDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in context.ChangedFiles)
        {
            var normalized = NormalizePath(file);
            var firstSlash = normalized.IndexOf('/');
            topDirs.Add(firstSlash > 0 ? normalized[..firstSlash] : "(root)");
        }
        return topDirs.Count;
    }
}
