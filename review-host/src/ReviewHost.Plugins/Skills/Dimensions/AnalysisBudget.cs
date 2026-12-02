using System.Diagnostics;
using ReviewHost.Contracts;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// The wall-clock budget of one PR risk run (<c>prRisk.timeBudgetSeconds</c>). The clock starts when the budget is created.
/// A budget without a limit is never used up.
/// </summary>
public sealed class AnalysisBudget
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly TimeSpan? _limit;

    /// <param name="limit">The time the run may take, or null for no limit.</param>
    public AnalysisBudget(TimeSpan? limit) => _limit = limit;

    /// <summary>A budget that is never used up.</summary>
    public static AnalysisBudget Unlimited() => new(null);

    /// <summary>The budget for <c>prRisk.timeBudgetSeconds</c>: zero or less means no limit.</summary>
    public static AnalysisBudget FromSeconds(int seconds) =>
        new(seconds > 0 ? TimeSpan.FromSeconds(seconds) : null);

    /// <summary>True when the budget has a limit and the limit has passed.</summary>
    public bool IsExhausted => _limit.HasValue && _clock.Elapsed >= _limit.Value;

    /// <summary>The time left, never below zero; <paramref name="ceiling"/> when there is no limit or more time is left.</summary>
    public TimeSpan RemainingUpTo(TimeSpan ceiling)
    {
        if (!_limit.HasValue)
            return ceiling;
        var left = _limit.Value - _clock.Elapsed;
        if (left < TimeSpan.Zero)
            left = TimeSpan.Zero;
        return left < ceiling ? left : ceiling;
    }
}

/// <summary>A dimension analyzer that spends real time (it walks the tree or runs git) and so honours the run budget.</summary>
public interface IBudgetedDimensionAnalyzer : IDimensionAnalyzer
{
    /// <summary>Evaluate this dimension within <paramref name="budget"/>.</summary>
    DimensionResult Analyze(ReviewContext context, AnalysisBudget budget);
}

internal static class SkippedDimension
{
    /// <summary>The raw score a skipped dimension counts at, at least: neutral, not zero.</summary>
    internal const double NeutralScore = 0.5;

    /// <summary>
    /// A dimension that did not run. It keeps its weight and counts as unknown in the risk score (see <see cref="RiskAggregator"/>), so a skip never
    /// lowers the score, and it raises an Info finding that names the dimension and the reason.
    /// </summary>
    internal static DimensionResult Result(string dimension, string label, string reason, double weight) =>
        new()
        {
            Dimension = dimension,
            RawScore = NeutralScore,
            Weight = weight,
            Level = DimensionSeverityLevel.Medium,
            SkippedReason = reason,
            Summary = $"{label} skipped ({reason}).",
            Findings =
            [
                new Finding
                {
                    Id = "PrRisk-DimensionSkipped",
                    Severity = Severity.Info,
                    Rule = "PrRisk",
                    Message = $"{label} did not run ({reason}); the risk score counts it as unknown, not as zero.",
                    File = "",
                    Category = "Risk",
                    Suggestion = "Raise prRisk.timeBudgetSeconds, or run the review on a smaller change.",
                    Confidence = 1.0,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-DimensionSkipped")
                }
            ]
        };
}
