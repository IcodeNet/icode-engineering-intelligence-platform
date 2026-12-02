namespace ReviewHost.Contracts;

/// <summary>How many secrets or personal data items were replaced with <c>[REDACTED:&lt;id&gt;]</c>, by the text they came from.</summary>
/// <param name="Diff">Replacements in the unified diff.</param>
/// <param name="PrTitle">Replacements in the pull request title.</param>
/// <param name="PrBody">Replacements in the pull request body.</param>
/// <param name="WorkItems">Replacements in linked work-item text (titles, types, states, comment authors and comment text).</param>
/// <param name="PathNotes">Replacements in the <c>ai.pathNotes</c> sent with the prompt and in the file names listed with them (since run-summary 1.8).</param>
/// <param name="Timeouts">Texts replaced whole by <c>[REDACTED:timeout]</c> because a redaction pattern timed out or the run's redaction time budget was used up. Such a text adds nothing to the other counts.</param>
public sealed record AiRedactionCounts(int Diff, int PrTitle, int PrBody, int WorkItems, int Timeouts = 0, int PathNotes = 0);

/// <summary>
/// What the host-side finding validator did to the findings of one reply. A finding is dropped when it cannot be read
/// (<paramref name="Malformed"/>), names a file that is not in the diff (<paramref name="FileNotInDiff"/>) or a line outside every changed
/// hunk of its file (<paramref name="LineNotInDiff"/>). The other two count findings that were kept and changed: the severity lowered to the cap
/// (<paramref name="SeverityCapped"/>) and a text cut to its length limit (<paramref name="TextShortened"/>).
/// </summary>
public sealed record AiValidationCounts(int Malformed, int FileNotInDiff, int LineNotInDiff, int SeverityCapped, int TextShortened);

/// <summary>
/// Token counts a model client reports for one call, whatever the provider. A count the provider does not report is null.
/// <paramref name="CachedInputTokens"/> is the part of <paramref name="InputTokens"/> that the provider read from a cache; it is null when the provider reports none.
/// </summary>
public sealed record AiUsage(int? InputTokens, int? OutputTokens, int? CachedInputTokens = null);

/// <summary>
/// One provider of the <c>ai.fallback</c> chain as the run used it. <paramref name="Provider"/> and <paramref name="Model"/> are the policy values (a short label, never an endpoint or a key);
/// <paramref name="Outcome"/> is <c>completed</c> when this provider's reply was read, otherwise the reason code that ended it or kept it from being called, for example <c>http-503</c>,
/// <c>timeout</c>, <c>provider-not-allowed</c>, <c>model-not-allowed</c>, <c>host-not-allowed</c>, <c>not-configured</c>, <c>cost-cap</c> or <c>deadline</c>.
/// </summary>
public sealed record AiChainEntry(string Provider, string Model, string Outcome);

/// <summary>
/// What one AI review call used. The AI plugin records it on <see cref="ReviewContext.AiAudit"/>; the host turns it into the
/// <c>Ai</c> block of <c>run-summary.json</c>. It never holds the endpoint, the key or any prompt content.
/// </summary>
public sealed record AiCallRecord
{
    /// <summary><c>completed</c> when the model answered, <c>failed</c> when the call threw, <c>skipped</c> when the plugin chose not to call (see <see cref="Reason"/>).</summary>
    public required string Status { get; init; }
    /// <summary>Why no call was made when <see cref="Status"/> is <c>skipped</c>; null otherwise.</summary>
    public string? Reason { get; init; }
    /// <summary>The provider that served the call, for example <c>azure-openai</c>. Never an endpoint URL.</summary>
    public required string Provider { get; init; }
    /// <summary>The model or deployment name that was called.</summary>
    public required string Model { get; init; }
    /// <summary>The version of the built-in prompt templates.</summary>
    public required string PromptVersion { get; init; }
    /// <summary>SHA-256 (lower-case hex) of the system prompt and the user-message templates, not of the PR content.</summary>
    public required string PromptSha256 { get; init; }
    /// <summary>Tokens the response reported; null when no response arrived.</summary>
    public AiUsage? Usage { get; init; }
    /// <summary>True when the diff or the PR context was cut to fit a limit before it was sent.</summary>
    public bool Truncated { get; init; }
    /// <summary>Redaction counts by source, taken before truncation.</summary>
    public required AiRedactionCounts Redactions { get; init; }
    /// <summary>Calls made to the model for this review: 1, plus one for a response-format fallback and one for the repair retry. Null when no call was made.</summary>
    public int? Attempts { get; init; }
    /// <summary>The response format of the last call: <c>json-schema</c>, <c>json-object</c> or <c>none</c>. Null when no call was made.</summary>
    public string? ResponseFormat { get; init; }
    /// <summary>True when a <c>json-schema</c> request was refused with HTTP 400 and the call was repeated in <c>json-object</c> mode.</summary>
    public bool? ResponseFormatFallback { get; init; }
    /// <summary>The finish reason the provider reported for the last reply, in lower case, for example <c>stop</c> or <c>length</c>. Null when it reported none.</summary>
    public string? FinishReason { get; init; }
    /// <summary>True when the last reply stopped at the output token limit.</summary>
    public bool? OutputTruncated { get; init; }
    /// <summary>What the finding validator dropped and changed. Null when no reply was read.</summary>
    public AiValidationCounts? Validation { get; init; }
    /// <summary>The providers the run went through, in order, when <c>ai.fallback</c> is set and a call was attempted; null otherwise.</summary>
    public IReadOnlyList<AiChainEntry>? Chain { get; init; }
}

/// <summary>Holds the <see cref="AiCallRecord"/> of a run. One instance is shared by every plugin of a run; it is safe to share between threads.</summary>
public sealed class AiAuditSink
{
    private readonly object _gate = new();
    private AiCallRecord? _call;

    /// <summary>The recorded call, or null when no AI call was attempted.</summary>
    public AiCallRecord? Call
    {
        get { lock (_gate) return _call; }
    }

    /// <summary>Records an AI call.</summary>
    public void Record(AiCallRecord call)
    {
        lock (_gate) _call = call;
    }
}
