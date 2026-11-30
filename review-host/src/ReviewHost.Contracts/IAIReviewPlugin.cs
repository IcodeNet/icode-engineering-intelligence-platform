namespace ReviewHost.Contracts;

/// <summary>
/// Marker for AI/reasoning plugins. Gate exclusion is policy-driven via advisoryOnly;
/// this interface allows host or tooling to detect AI plugins.
/// </summary>
public interface IAIReviewPlugin : IReviewPlugin
{
}
