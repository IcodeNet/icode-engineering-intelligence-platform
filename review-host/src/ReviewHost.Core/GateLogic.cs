using System.Collections.Generic;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Gate evaluation: compare worst finding severity to policy threshold (PRD §9).
/// Findings from AI plugins (<see cref="AIPluginNames"/>) and EIP's own configuration findings
/// (<see cref="ConfigurationRule"/>) never gate, whatever the policy says.
/// </summary>
public static class GateLogic
{
    /// <summary>Rule id of the host's configuration warnings. They describe EIP's setup, not the code under review, so they never gate.</summary>
    public const string ConfigurationRule = "EIP-Config";

    /// <summary>
    /// Returns true if the run passes the gate. When advisoryOnly is true, always returns true.
    /// Suppressed findings are excluded from gate evaluation.
    /// Findings from AI plugins and configuration findings (<see cref="ConfigurationRule"/>) are always excluded from the gate.
    /// When advisoryOnlyPluginNames is non-null, findings from those plugins are also excluded.
    /// </summary>
    public static bool Passes(IReadOnlyList<Finding> findings, GateConfig gate, IReadOnlySet<string>? advisoryOnlyPluginNames = null)
    {
        if (gate.AdvisoryOnly)
            return true;

        var activeFindings = findings
            .Where(f => !f.IsSuppressed && !AIPluginNames.IsAIPlugin(f.SourcePlugin) && f.Rule != ConfigurationRule)
            .ToList();

        if (advisoryOnlyPluginNames != null && advisoryOnlyPluginNames.Count > 0)
            activeFindings = activeFindings.Where(f => f.SourcePlugin == null || !advisoryOnlyPluginNames.Contains(f.SourcePlugin)).ToList();

        if (activeFindings.Count == 0)
            return true;

        var worst = WorstSeverity(activeFindings);
        return (int)worst < (int)gate.FailThreshold;
    }

    public static Severity WorstSeverity(IReadOnlyList<Finding> findings)
    {
        if (findings.Count == 0)
            return Severity.Info;

        return findings.Max(f => f.Severity);
    }
}
