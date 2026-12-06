using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Plugins.Autofix;

/// <summary>
/// Decides whether a finding may be sent to a model for a fix (<c>docs/design/ai-autofix.md</c>, Never in scope). Only rule-based findings with a
/// file and a line qualify; secret, <c>Blocker</c>, <c>Security</c>, ingested and AI findings never do, nor a finding near a line a secret finding flags.
/// </summary>
public static class FixEligibility
{
    /// <summary>The source plugin of ingested scanner results.</summary>
    public const string IngestPluginName = "SarifIngest";

    /// <summary>
    /// The reason <paramref name="finding"/> is refused, or null when it is eligible. <paramref name="runFindings"/> are the other findings of the run:
    /// a secret finding in the same file without a line, or on a line of the excerpt that would be sent, makes the finding ineligible.
    /// </summary>
    public static string? Check(Finding finding, IReadOnlyList<Finding>? runFindings, FixLimits limits)
    {
        if (SecretFindings.IsSecret(finding))
            return FixReasons.NotEligibleSecret;
        if (finding.Severity >= Severity.Blocker)
            return FixReasons.NotEligibleBlocker;
        if (string.Equals(finding.Category?.Trim(), "Security", StringComparison.OrdinalIgnoreCase))
            return FixReasons.NotEligibleSecurity;
        if (string.Equals(finding.SourcePlugin, IngestPluginName, StringComparison.OrdinalIgnoreCase))
            return FixReasons.NotEligibleIngested;
        if (AIPluginNames.IsAIPlugin(finding.SourcePlugin) || finding.Rule.StartsWith("AI-", StringComparison.OrdinalIgnoreCase))
            return FixReasons.NotEligibleAi;
        if (finding.IsSuppressed)
            return FixReasons.NotEligibleSuppressed;
        if (string.IsNullOrWhiteSpace(finding.File) || finding.Line is not { } line || line < 1)
            return FixReasons.NotEligibleNoLocation;
        if (finding.Fix != null)
            return FixReasons.NotEligibleHasFix;
        if (FixPaths.Check(finding.File, limits) is { } pathReason)
            return pathReason;

        var reach = limits.LineWindow + Math.Max(0, limits.ContextLines);
        foreach (var other in runFindings ?? Array.Empty<Finding>())
        {
            if (!SecretFindings.IsSecret(other) || !string.Equals(other.File?.Trim(), finding.File.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            if (other.Line is not { } otherLine || otherLine < 1 || Math.Abs(otherLine - line) <= reach)
                return FixReasons.NotEligibleSecret;
        }

        return null;
    }
}
