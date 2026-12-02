using ReviewHost.Contracts;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Collects DimensionResult from all analyzers, computes a weighted overall risk score (0-100),
/// assigns a risk tier, and merges all per-dimension findings into a single list.
/// </summary>
public static class RiskAggregator
{
    /// <param name="dimensionResults">The result of each dimension analyzer that ran.</param>
    /// <param name="riskScoreThreshold">The risk score above which a <c>PrRisk-RiskScore</c> finding is added.</param>
    /// <param name="additionalFindings">Findings that belong to no single dimension (one finding for a function that is over several limits). They are added after the dimension findings and do not affect the score or the tier.</param>
    public static AggregatedRiskResult Aggregate(
        IReadOnlyList<DimensionResult> dimensionResults, int riskScoreThreshold = 70, IReadOnlyList<Finding>? additionalFindings = null)
    {
        if (dimensionResults.Count == 0)
            return new AggregatedRiskResult();

        var totalWeight = 0.0;
        var weightedSum = 0.0;
        var allFindings = new List<Finding>();

        // A dimension that did not run counts at its own weight as unknown: the larger of a neutral score and the average of the
        // dimensions that ran. So a skip never lowers the score, and a risky pull request keeps its PrRisk-RiskScore finding.
        var measuredWeight = 0.0;
        var measuredSum = 0.0;
        foreach (var d in dimensionResults.Where(r => r.SkippedReason == null))
        {
            measuredSum += d.RawScore * d.Weight;
            measuredWeight += d.Weight;
        }
        var skippedScore = Math.Max(SkippedDimension.NeutralScore, measuredWeight > 0 ? measuredSum / measuredWeight : 0.0);

        foreach (var d in dimensionResults)
        {
            weightedSum += (d.SkippedReason != null ? skippedScore : d.RawScore) * d.Weight;
            totalWeight += d.Weight;
            allFindings.AddRange(d.Findings);
        }

        if (additionalFindings != null)
            allFindings.AddRange(additionalFindings);

        var normalizedScore = totalWeight > 0
            ? Math.Clamp(weightedSum / totalWeight, 0.0, 1.0)
            : 0.0;

        var riskScore = (int)Math.Round(normalizedScore * 100);
        var riskTier = DeriveTier(riskScore);

        if (riskScore > riskScoreThreshold)
        {
            allFindings.Add(new Finding
            {
                Id = "PrRisk-RiskScore",
                Severity = Severity.Minor,
                Rule = "PrRisk",
                Message = $"PR risk score is {riskScore}/100; threshold is {riskScoreThreshold}.",
                File = "",
                Category = "Risk",
                Suggestion = "Use this PR's risk signals to prioritize reviewer focus and targeted testing.",
                Confidence = 0.8,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-RiskScore")
            });
        }

        return new AggregatedRiskResult
        {
            RiskScore = riskScore,
            RiskTier = riskTier,
            DimensionResults = dimensionResults,
            Findings = allFindings
        };
    }

    private static string DeriveTier(int score) => score switch
    {
        >= 85 => "High",
        >= 60 => "Medium",
        _ => "Low"
    };
}
