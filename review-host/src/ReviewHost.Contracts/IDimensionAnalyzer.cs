namespace ReviewHost.Contracts;

/// <summary>
/// Contract for a deterministic PR dimension analyzer. Each implementation examines
/// the review context and produces a single <see cref="DimensionResult"/> with
/// normalized score, severity level, and advisory findings.
/// </summary>
public interface IDimensionAnalyzer
{
    /// <summary>Stable dimension name used in policy config, findings, and output artifacts.</summary>
    string Name { get; }

    /// <summary>Evaluate this dimension against the PR context and return a structured result.</summary>
    DimensionResult Analyze(ReviewContext context);
}
