using System.Collections.Generic;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Gate evaluation: compare worst finding severity to policy threshold (PRD §9).
/// Findings from AI plugins (<see cref="AIPluginNames"/>), EIP's own configuration findings
/// (<see cref="ConfigurationRule"/>) and findings marked <see cref="Finding.Advisory"/> (an advisory ingest source) never gate, whatever the policy says.
/// With <see cref="GateConfig.NewFindingsOnly"/> a finding whose status is <see cref="FindingStatus.Existing"/> is also excluded, except secret findings (<see cref="SecretFindings.IsSecret"/>: <see cref="SecretScanPluginName"/> and ingested secret-scanner results) and findings marked <see cref="Finding.AlwaysGates"/>; the other exclusions still apply.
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

        var activeFindings = findings
            .Where(f => !f.IsSuppressed && IsGating(f, advisoryOnlyPluginNames))
            .Where(f => !gate.NewFindingsOnly || f.Status != FindingStatus.Existing || SecretFindings.IsSecret(f) || f.AlwaysGates)
            .ToList();

        if (activeFindings.Count == 0)
            return true;

        var worst = WorstSeverity(activeFindings);
        return (int)worst < (int)gate.FailThreshold;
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

    public static Severity WorstSeverity(IReadOnlyList<Finding> findings)
    {
        if (findings.Count == 0)
            return Severity.Info;

        return findings.Max(f => f.Severity);
    }
}
