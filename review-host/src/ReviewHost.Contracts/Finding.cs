namespace ReviewHost.Contracts;

/// <summary>
/// A single EIP finding (PRD §8.1).
/// IsSuppressed / SuppressionReason / SuppressionSource for the suppression engine.
/// SourcePlugin so the gate can exclude advisory-only plugin findings.
/// </summary>
public sealed record Finding
{
    public required string Id { get; init; }
    public required Severity Severity { get; init; }
    public required string Rule { get; init; }
    public required string Message { get; init; }
    public required string File { get; init; }
    public required string Category { get; init; }
    public int? Line { get; init; }
    public string? Suggestion { get; init; }

    /// <summary>Optional machine-applicable fix for the finding (see <see cref="FindingFix"/>). Only deterministic rules that know the exact fix set it; it is written to <c>findings.json</c> as <c>fix</c> and to <c>results.sarif</c> as <c>fixes</c>.</summary>
    public FindingFix? Fix { get; init; }
    public double? Confidence { get; init; }

    /// <summary>How far a function is over its per-function limits: the highest value divided by its limit, among the metrics over their limit. Only the
    /// <c>PrRisk-FunctionComplexity</c> finding sets it; <c>FindingTaxonomy</c> reads it for the fix effort. It is not written to any artefact.</summary>
    public double? OverLimitRatio { get; init; }
    public string? Fingerprint { get; init; }

    /// <summary>Line-independent fingerprint (rule, file, normalised message, occurrence index); see <c>FingerprintHelper.ComputeV2</c>.</summary>
    public string? FingerprintV2 { get; init; }

    /// <summary>Lifecycle status against the baseline: <see cref="FindingStatus.New"/> or <see cref="FindingStatus.Existing"/>. Null until the host assigns it; a null status counts as new.</summary>
    public string? Status { get; init; }

    /// <summary>Optional URL to rule documentation (wiki or help page) for reviewers.</summary>
    public string? RuleDocUrl { get; init; }

    // Suppression fields
    public bool IsSuppressed { get; init; }
    public string? SuppressionReason { get; init; }
    public string? SuppressionSource { get; init; }

    /// <summary>Login of the reviewer whose recorded dismissal suppresses the finding (<see cref="SuppressionSource"/> <c>decision</c>); null otherwise. Written to findings.json as <c>decidedBy</c> only when set.</summary>
    public string? DecidedBy { get; init; }

    /// <summary>Plugin that produced this finding; used to exclude advisory-only findings from the gate.</summary>
    public string? SourcePlugin { get; init; }

    /// <summary>True when the finding never affects the gate, whatever the policy says. Ingested scanner results use it for a source marked advisory, and the PrHygiene check for a rule in <c>warning</c> mode. It is reported as <c>advisoryOnly</c> in findings.json.</summary>
    public bool Advisory { get; init; }

    /// <summary>True when <c>gate.newFindingsOnly</c> never exempts the finding because it is in the baseline: it gates by its severity whatever its status. A gating ingest source uses it for its <c>ingest-incomplete</c> finding, so a scanner that stays broken keeps failing the gate.</summary>
    public bool AlwaysGates { get; init; }

    /// <summary>True when the finding blocks a gating run at any severity: <c>gate.failThreshold</c> and the <c>gate.newFindingsOnly</c> exemption do not apply to it.
    /// Only the PrHygiene check sets it, for a rule in <c>error</c> mode (<c>prHygiene.&lt;rule&gt;.mode: error</c>). An advisory gate, a suppression and
    /// <see cref="Advisory"/> (or <c>plugins.PrHygiene.advisoryOnly</c>) still keep it from blocking; see <c>GateLogic.Blocks</c>. Written to findings.json as
    /// <c>blocksAtAnySeverity</c> only when true (schema 1.7).</summary>
    public bool BlocksAtAnySeverity { get; init; }

    /// <summary>True when the finding reports a secret or credential that a scanner found, other than the built-in <c>SecretScan</c> check. SARIF ingest sets it for a source marked <c>secrets: true</c>, for a known secret scanner and for a result whose SARIF rule is tagged <c>secret</c>. <c>SecretFindings.IsSecret</c> is the one test for a secret finding. It is written to findings.json as <c>secret</c> only when true (schema 1.6).</summary>
    public bool IsSecret { get; init; }

    /// <summary>True when an <c>eip-ignore</c> marker in a changed file cannot suppress this finding (policy suppressions still apply). Ingested scanner results use it for a source that does not allow inline suppression.</summary>
    public bool NoInlineSuppression { get; init; }
}
