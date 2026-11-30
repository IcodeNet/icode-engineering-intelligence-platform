namespace ReviewHost.Contracts;

/// <summary>
/// Output of RiskAggregator: overall risk score, tier, per-dimension results, and merged findings.
/// Lives in Contracts so both Core and Plugins can reference it.
/// </summary>
public sealed record AggregatedRiskResult
{
    public int RiskScore { get; init; }
    public string RiskTier { get; init; } = "Low";
    public IReadOnlyList<DimensionResult> DimensionResults { get; init; } = [];
    public IReadOnlyList<Finding> Findings { get; init; } = [];
}
