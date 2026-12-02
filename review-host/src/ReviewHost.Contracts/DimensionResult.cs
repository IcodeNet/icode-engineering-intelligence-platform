namespace ReviewHost.Contracts;

/// <summary>
/// Output of a single dimension analyzer. Each dimension produces one result
/// containing a normalized score, severity level, advisory findings, and a human-readable summary.
/// </summary>
public sealed record DimensionResult
{
    /// <summary>Dimension name (e.g. "CyclomaticComplexity", "TestImpact").</summary>
    public required string Dimension { get; init; }

    /// <summary>Normalized score between 0.0 (no signal) and 1.0 (maximum signal).</summary>
    public double RawScore { get; init; }

    /// <summary>Policy-configured weight applied during aggregation.</summary>
    public double Weight { get; init; } = 1.0;

    /// <summary>Derived severity level based on thresholds.</summary>
    public DimensionSeverityLevel Level { get; init; } = DimensionSeverityLevel.Low;

    /// <summary>Human-readable explanation of what the analyzer detected.</summary>
    public string Summary { get; init; } = "";

    /// <summary>Why the dimension did not run (for example <c>timeout</c> or <c>time budget</c>), or null when it ran. The risk score counts a skipped dimension as unknown, not as zero.</summary>
    public string? SkippedReason { get; init; }

    /// <summary>Advisory findings produced by this dimension (zero or more).</summary>
    public IReadOnlyList<Finding> Findings { get; init; } = [];
}
