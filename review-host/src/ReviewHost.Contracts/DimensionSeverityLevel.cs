namespace ReviewHost.Contracts;

/// <summary>
/// Risk level for a single PR dimension analysis result.
/// Ordered for threshold comparison (Low &lt; Medium &lt; High &lt; Critical).
/// </summary>
public enum DimensionSeverityLevel
{
    Low = 0,
    Medium = 1,
    High = 2,
    Critical = 3
}
