using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Gate section of policy (PRD §9): threshold and advisory-only.
/// </summary>
public sealed record GateConfig
{
    public Severity FailThreshold { get; init; } = Severity.Blocker;
    public bool AdvisoryOnly { get; init; } = true;
    /// <summary>When true, only findings with status <c>new</c> (not in the baseline) can fail the gate. Without a baseline every finding is new. Default false.</summary>
    public bool NewFindingsOnly { get; init; }
    /// <summary>Max seconds per plugin run. Default 30; 0 = use default.</summary>
    public int PluginTimeoutSeconds { get; init; } = 30;
}
