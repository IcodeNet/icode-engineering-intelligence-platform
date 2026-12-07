using System.Collections.Generic;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Gate evaluation: compare worst finding severity to policy threshold (PRD §9).
/// Findings from AI plugins (<see cref="AIPluginNames"/>), EIP's own configuration findings
/// (<see cref="ConfigurationRule"/>) and findings marked <see cref="Finding.Advisory"/> (an advisory ingest source, or a PrHygiene rule in <c>warning</c> mode) never gate, whatever the policy says.
/// With <see cref="GateConfig.NewFindingsOnly"/> a finding whose status is <see cref="FindingStatus.Existing"/> is also excluded, except secret findings (<see cref="SecretFindings.IsSecret"/>: <see cref="SecretScanPluginName"/> and ingested secret-scanner results) and findings marked <see cref="Finding.AlwaysGates"/>; the other exclusions still apply.
/// A finding marked <see cref="Finding.BlocksAtAnySeverity"/> (a PrHygiene rule in <c>error</c> mode) skips both the severity test and the "new findings only" exemption; the other exclusions still apply.
/// </summary>
public static class GateLogic
{
    /// <summary>Plugin whose findings <see cref="GateConfig.NewFindingsOnly"/> never exempts: a secret gates by the threshold whatever its status, because "existing" is a text match and a swapped secret of the same pattern in the same file matches.</summary>
    public const string SecretScanPluginName = "SecretScan";

    /// <summary>Rule id of the host's configuration warnings. They describe EIP's setup, not the code under review, so they never gate.</summary>
    public const string ConfigurationRule = "EIP-Config";

    /// <summary>
    /// Returns true if the run passes the gate. When advisoryOnly is true, always returns true.
    /// Suppressed findings are excluded from gate evaluation.
    /// Findings from AI plugins, configuration findings (<see cref="ConfigurationRule"/>) and advisory findings (<see cref="Finding.Advisory"/>) are always excluded from the gate.
    /// When advisoryOnlyPluginNames is non-null, findings from those plugins are also excluded.
    /// </summary>
    public static bool Passes(IReadOnlyList<Finding> findings, GateConfig gate, IReadOnlySet<string>? advisoryOnlyPluginNames = null)
    {
        if (gate.AdvisoryOnly)
            return true;

        return !findings.Any(f => Blocks(f, gate, advisoryOnlyPluginNames));
    }

    /// <summary>
    /// Returns true when the finding alone fails the gate: the gate is not advisory only, the finding is not suppressed, it counts by its source
    /// (<see cref="IsGating"/>), <see cref="GateConfig.NewFindingsOnly"/> does not exempt it, and its severity is at or above <see cref="GateConfig.FailThreshold"/>.
    /// A finding marked <see cref="Finding.BlocksAtAnySeverity"/> (a PrHygiene rule in <c>error</c> mode) needs only the first three: the severity test and the
    /// "new findings only" exemption are skipped for it.
    /// <see cref="Passes"/> fails exactly when one finding blocks, and the "Pre-merge checks" block of report.md uses the same test, so they cannot drift.
    /// </summary>
    public static bool Blocks(Finding finding, GateConfig gate, IReadOnlySet<string>? advisoryOnlyPluginNames = null)
    {
        if (gate.AdvisoryOnly || finding.IsSuppressed || !IsGating(finding, advisoryOnlyPluginNames))
            return false;
        if (finding.BlocksAtAnySeverity)
            return true;
        return (!gate.NewFindingsOnly || finding.Status != FindingStatus.Existing || SecretFindings.IsSecret(finding) || finding.AlwaysGates)
            && (int)finding.Severity >= (int)gate.FailThreshold;
    }

    /// <summary>
    /// Returns true when the finding can count towards the gate by its source: it is not from an AI plugin,
    /// not an EIP configuration finding, not marked <see cref="Finding.Advisory"/> and not from a plugin in <paramref name="advisoryOnlyPluginNames"/>.
    /// Suppression is separate (<see cref="Finding.IsSuppressed"/>). <see cref="Passes"/> and the
    /// <c>advisoryOnly</c> field in findings.json both use this method, so they cannot drift.
    /// </summary>
    public static bool IsGating(Finding finding, IReadOnlySet<string>? advisoryOnlyPluginNames = null)
    {
        if (AIPluginNames.IsAIPlugin(finding.SourcePlugin) || finding.Rule == ConfigurationRule || finding.Advisory)
            return false;
        return finding.SourcePlugin == null
            || advisoryOnlyPluginNames == null
            || !advisoryOnlyPluginNames.Contains(finding.SourcePlugin);
    }

    /// <summary>
    /// The console line for a run whose findings fail the gate: it names each pull request rule in <c>error</c> mode whose finding blocks (through
    /// <paramref name="errorModeRuleName"/>, which turns a finding's rule into a name such as <c>prHygiene.title</c>; the rule id is used when it returns null),
    /// and adds the threshold clause only when a finding also blocks by its severity.
    /// </summary>
    public static string FailureMessage(IReadOnlyList<Finding> findings, GateConfig gate, IReadOnlySet<string>? advisoryOnlyPluginNames, Func<string, string?> errorModeRuleName)
    {
        var blocking = findings.Where(f => Blocks(f, gate, advisoryOnlyPluginNames)).ToList();
        var errorRules = blocking.Where(f => f.BlocksAtAnySeverity)
            .Select(f => errorModeRuleName(f.Rule) ?? TextNormaliser.StripUnsafeCharacters(f.Rule))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var parts = new List<string>();
        if (errorRules.Count > 0)
            parts.Add($"{(errorRules.Count == 1 ? "the pull request rule" : "the pull request rules")} {string.Join(", ", errorRules)} in error mode (prHygiene.<rule>.mode: error, which blocks at any severity) reported a problem");
        if (blocking.Any(f => !f.BlocksAtAnySeverity) || parts.Count == 0)
            parts.Add($"worst severity >= {gate.FailThreshold}");
        return "EIP gate failed: " + string.Join("; and ", parts);
    }

    public static Severity WorstSeverity(IReadOnlyList<Finding> findings)
    {
        if (findings.Count == 0)
            return Severity.Info;

        return findings.Max(f => f.Severity);
    }
}
