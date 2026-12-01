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
    public double? Confidence { get; init; }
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

    /// <summary>Plugin that produced this finding; used to exclude advisory-only findings from the gate.</summary>
    public string? SourcePlugin { get; init; }
}
