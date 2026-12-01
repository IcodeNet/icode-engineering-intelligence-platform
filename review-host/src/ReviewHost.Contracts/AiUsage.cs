namespace ReviewHost.Contracts;

/// <summary>How many secrets or personal data items were replaced with <c>[REDACTED:&lt;id&gt;]</c>, by the text they came from.</summary>
/// <param name="Diff">Replacements in the unified diff.</param>
/// <param name="PrTitle">Replacements in the pull request title.</param>
/// <param name="PrBody">Replacements in the pull request body.</param>
/// <param name="WorkItems">Replacements in linked work-item text (titles, types, states, comment authors and comment text).</param>
public sealed record AiRedactionCounts(int Diff, int PrTitle, int PrBody, int WorkItems);

/// <summary>
/// What one AI review call used. The AI plugin records it on <see cref="ReviewContext.AiAudit"/>; the host turns it into the
/// <c>Ai</c> block of <c>run-summary.json</c>. It never holds the endpoint, the key or any prompt content.
/// </summary>
public sealed record AiUsage
{
    /// <summary><c>completed</c> when the model answered, <c>failed</c> when the call threw.</summary>
    public required string Status { get; init; }
    /// <summary>The deployment name that was called.</summary>
    public required string Deployment { get; init; }
    /// <summary>The version of the built-in prompt templates.</summary>
    public required string PromptVersion { get; init; }
    /// <summary>SHA-256 (lower-case hex) of the system prompt and the user-message templates, not of the PR content.</summary>
    public required string PromptSha256 { get; init; }
    /// <summary>Input tokens reported by the response; null when no response arrived.</summary>
    public int? InputTokens { get; init; }
    /// <summary>Output tokens reported by the response; null when no response arrived.</summary>
    public int? OutputTokens { get; init; }
    /// <summary>True when the diff or the PR context was cut to fit a limit before it was sent.</summary>
    public bool Truncated { get; init; }
    /// <summary>Redaction counts by source, taken before truncation.</summary>
    public required AiRedactionCounts Redactions { get; init; }
}

/// <summary>Holds the <see cref="AiUsage"/> of a run. One instance is shared by every plugin of a run; it is safe to share between threads.</summary>
public sealed class AiAuditSink
{
    private readonly object _gate = new();
    private AiUsage? _usage;

    /// <summary>The recorded usage, or null when no AI call was attempted.</summary>
    public AiUsage? Usage
    {
        get { lock (_gate) return _usage; }
    }

    /// <summary>Records the usage of an AI call.</summary>
    public void Record(AiUsage usage)
    {
        lock (_gate) _usage = usage;
    }
}
