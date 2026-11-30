using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Builds deterministic PR risk metrics summary from PrRisk findings and run context.
/// Supports both the legacy findings-based path and the new AggregatedRiskResult path.
/// </summary>
public static class PrRiskMetricsBuilder
{
    public static PrRiskMetricsSummary Build(IReadOnlyList<Finding> findings, int changedFileCount, int diffLineCount, AggregatedRiskResult? aggregated = null)
    {
        var activePrRisk = findings
            .Where(f => !f.IsSuppressed && string.Equals(f.Rule, "PrRisk", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var triggeredSignals = activePrRisk
            .Select(f => f.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var signalCounts = activePrRisk
            .GroupBy(f => f.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        int? score;
        string tier;
        IReadOnlyList<DimensionScoreEntry> dimensionScores;

        if (aggregated != null)
        {
            score = aggregated.RiskScore;
            tier = aggregated.RiskTier;
            dimensionScores = aggregated.DimensionResults
                .Select(d => new DimensionScoreEntry
                {
                    Name = d.Dimension,
                    RawScore = Math.Round(d.RawScore, 3),
                    Level = d.Level.ToString(),
                    Summary = d.Summary
                })
                .ToList();
        }
        else
        {
            score = ExtractRiskScore(activePrRisk);
            tier = DeriveTier(score, activePrRisk.Count);
            dimensionScores = Array.Empty<DimensionScoreEntry>();
        }

        return new PrRiskMetricsSummary
        {
            RiskScore = score,
            RiskTier = tier,
            ActivePrRiskFindings = activePrRisk.Count,
            TriggeredSignals = triggeredSignals,
            SignalCounts = signalCounts,
            ChangedFileCount = changedFileCount,
            DiffLineCount = diffLineCount,
            HasTestImpactGap = signalCounts.ContainsKey("PrRisk-TestImpactGap"),
            DimensionScores = dimensionScores
        };
    }

    private static int? ExtractRiskScore(IReadOnlyList<Finding> activePrRisk)
    {
        var scoreFinding = activePrRisk.FirstOrDefault(f => string.Equals(f.Id, "PrRisk-RiskScore", StringComparison.OrdinalIgnoreCase));
        if (scoreFinding == null || string.IsNullOrWhiteSpace(scoreFinding.Message))
            return null;

        var match = Regex.Match(scoreFinding.Message, @"\b(\d{1,3})/100\b");
        if (!match.Success)
            return null;
        if (!int.TryParse(match.Groups[1].Value, out var score))
            return null;
        return Math.Clamp(score, 0, 100);
    }

    private static string DeriveTier(int? score, int activeFindingCount)
    {
        if (score.HasValue)
        {
            if (score.Value >= 85) return "High";
            if (score.Value >= 60) return "Medium";
            return "Low";
        }

        if (activeFindingCount >= 4) return "High";
        if (activeFindingCount >= 2) return "Medium";
        return "Low";
    }
}
