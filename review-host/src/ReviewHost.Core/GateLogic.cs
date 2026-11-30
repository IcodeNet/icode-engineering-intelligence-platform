using System.Collections.Generic;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Gate evaluation: compare worst finding severity to policy threshold (PRD §9).
/// Advisory-only: never fail the job based on findings.
/// </summary>
public static class GateLogic
{
    /// <summary>
    /// Returns true if the run passes the gate. When advisoryOnly is true, always returns true.
    /// Suppressed findings are excluded from gate evaluation.
    /// When advisoryOnlyPluginNames is non-null, findings from those plugins are excluded from the gate.
    /// </summary>
    public static bool Passes(IReadOnlyList<Finding> findings, GateConfig gate, IReadOnlySet<string>? advisoryOnlyPluginNames = null)
    {
        if (gate.AdvisoryOnly)
            return true;

        var activeFindings = findings.Where(f => !f.IsSuppressed).ToList();

        if (advisoryOnlyPluginNames != null && advisoryOnlyPluginNames.Count > 0)
            activeFindings = activeFindings.Where(f => f.SourcePlugin == null || !advisoryOnlyPluginNames.Contains(f.SourcePlugin)).ToList();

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
