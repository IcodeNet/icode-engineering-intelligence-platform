using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// The <c>Ai</c> block of <c>run-summary.json</c>: what the AI review used in one run. It never holds the endpoint, the key or any
/// prompt content. When <c>ai.enabled</c> is false the block is <c>{ Enabled: false, Status: "disabled" }</c> and every other
/// property is null.
/// </summary>
public sealed record AiAudit
{
    /// <summary>The value of <c>ai.enabled</c> in the effective policy.</summary>
    public bool Enabled { get; init; }
    /// <summary><c>disabled</c> (policy off), <c>skipped</c> (policy on, no call made: no credentials, no diff, an unsupported provider, a refused <c>ai.baseUrl</c>, a diff that could not be redacted in time, a provider, model or host that the policy does not allow, a cost cap, or the plugin is off), <c>completed</c> or <c>failed</c> (the call threw, the reply could not be read, or the plugin timed out or threw).</summary>
    public string Status { get; init; } = AiAuditStatus.Disabled;
    /// <summary>A short reason code when the plugin recorded <c>skipped</c> after it had set up the call, or <c>failed</c> with a known cause (see <see cref="AiAuditReasons"/>); null otherwise.</summary>
    public string? Reason { get; init; }
    /// <summary>The provider that served the call, for example <c>azure-openai</c>. Never an endpoint URL or a key.</summary>
    public string? Provider { get; init; }
    /// <summary>The model or deployment name that was called.</summary>
    public string? Model { get; init; }
    /// <summary>The version of the built-in prompt templates (<c>AICodeReviewPlugin.PromptVersion</c>).</summary>
    public string? PromptVersion { get; init; }
    /// <summary>SHA-256 (lower-case hex) of the system prompt plus the user-message templates, not of the PR content. A repository prompt override changes it.</summary>
    public string? PromptSha256 { get; init; }
    /// <summary>Input tokens from the response usage.</summary>
    public int? InputTokens { get; init; }
    /// <summary>Output tokens from the response usage.</summary>
    public int? OutputTokens { get; init; }
    /// <summary>The part of <see cref="InputTokens"/> that the provider read from a cache. Null when the provider reports none. The estimated cost prices these tokens as normal input.</summary>
    public int? CachedInputTokens { get; init; }
    /// <summary>Tokens times the policy rates, divided by one million. Null unless both rates are set and the response reported usage.</summary>
    public decimal? EstimatedCost { get; init; }
    /// <summary>The currency of <see cref="EstimatedCost"/> (<c>ai.costCurrency</c>); null when the cost is null.</summary>
    public string? Currency { get; init; }
    /// <summary>True when the diff or the PR context was cut to fit a limit.</summary>
    public bool? Truncated { get; init; }
    /// <summary>Redaction counts by source, taken before truncation.</summary>
    public AiRedactionCounts? Redactions { get; init; }
    /// <summary>AI findings the plugin returned.</summary>
    public int? FindingsReturned { get; init; }
    /// <summary>AI findings left after <c>ai.minConfidence</c>.</summary>
    public int? FindingsKept { get; init; }
    /// <summary>The <c>ai.minConfidence</c> that applied.</summary>
    public double? MinConfidence { get; init; }
    /// <summary>AI findings dropped because their confidence was below <see cref="MinConfidence"/>.</summary>
    public int? FindingsBelowMinConfidence { get; init; }
    /// <summary>Calls made to the model: 1, plus one for a response-format fallback and one for the repair retry. Null when no call was made.</summary>
    public int? Attempts { get; init; }
    /// <summary>The response format of the last call: <c>json-schema</c>, <c>json-object</c> or <c>none</c>.</summary>
    public string? ResponseFormat { get; init; }
    /// <summary>True when a <c>json-schema</c> request was refused with HTTP 400 and the call was repeated in <c>json-object</c> mode.</summary>
    public bool? ResponseFormatFallback { get; init; }
    /// <summary>The finish reason the provider reported for the last reply, in lower case. Null when it reported none.</summary>
    public string? FinishReason { get; init; }
    /// <summary>True when the last reply stopped at the output token limit.</summary>
    public bool? OutputTruncated { get; init; }
    /// <summary>What the finding validator dropped (unreadable, file not in the diff, line outside the hunks) and changed (severity cap, shortened text) before <see cref="FindingsReturned"/> was counted.</summary>
    public AiValidationCounts? Validation { get; init; }
    /// <summary>
    /// The providers the run went through when <c>ai.fallback</c> is set and a call was attempted: one entry per provider in order, each with the provider label, the model and an outcome
    /// (<c>completed</c> or a reason code). <see cref="Provider"/> and <see cref="Model"/> name the provider that served the run, or the last one tried. Null otherwise.
    /// </summary>
    public IReadOnlyList<AiChainEntry>? Chain { get; init; }
}

/// <summary>The values of <see cref="AiAudit.Status"/>.</summary>
public static class AiAuditStatus
{
    public const string Disabled = "disabled";
    public const string Skipped = "skipped";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

/// <summary>The values of <see cref="AiAudit.Reason"/>.</summary>
public static class AiAuditReasons
{
    /// <summary>The diff could not be redacted before the time limit, so no part of it was sent and no call was made.</summary>
    public const string DiffRedactionTimedOut = "diff-redaction-timed-out";
    /// <summary>The call did not finish within <c>ai.timeoutSeconds</c>.</summary>
    public const string Timeout = "timeout";
    /// <summary>The provider stopped the reply at the output token limit and nothing in it could be read.</summary>
    public const string OutputTruncated = "output-truncated";
    /// <summary>The reply was not the JSON object the prompt asks for, also after the repair retry.</summary>
    public const string ReplyNotJson = "reply-not-json";
    /// <summary>The call failed for a reason that is not one of the others (a network error, for example).</summary>
    public const string ProviderError = "provider-error";
    /// <summary>No call was made: <c>ai.allowedProviders</c> is not empty and does not list the provider.</summary>
    public const string ProviderNotAllowed = "provider-not-allowed";
    /// <summary>No call was made: <c>ai.allowedModels</c> is not empty and has no entry that matches the model.</summary>
    public const string ModelNotAllowed = "model-not-allowed";
    /// <summary>No call was made: the host of the endpoint is not in <c>ai.allowedHosts</c>.</summary>
    public const string HostNotAllowed = "host-not-allowed";
    /// <summary><c>ai.maxCostPerRun</c> would be exceeded: no call was made, or the run stopped before the next call (a fallback provider or the repair call).</summary>
    public const string CostCap = "cost-cap";
    /// <summary><c>ai.maxCostPerRun</c> is set without both cost rates, so a call cannot be priced and none is made.</summary>
    public const string CostRatesMissing = "cost-rates-missing";
    /// <summary>A fallback provider could not be set up (no credentials, a refused <c>baseUrl</c>), so it was not called. Appears in <see cref="AiAudit.Chain"/> only.</summary>
    public const string NotConfigured = "not-configured";
    /// <summary>No time was left of the single <c>ai.timeoutSeconds</c> deadline for a fallback provider. Appears in <see cref="AiAudit.Chain"/> only.</summary>
    public const string Deadline = "deadline";
    /// <summary>The <see cref="AiChainEntry.Outcome"/> of the provider whose reply was read.</summary>
    public const string Completed = "completed";

    /// <summary>The policy sets <c>ai.allowedProviders</c>, <c>ai.allowedModels</c>, <c>ai.allowedHosts</c> or <c>ai.maxCostPerRun</c> with a value that cannot be read, so no call is made.</summary>
    public const string GovernanceInvalid = "governance-invalid";

    /// <summary>The reason for a call that ended with an HTTP error status, for example <c>http-429</c>. The status is a number the provider sent, never text.</summary>
    public static string ForHttpStatus(int status) => $"http-{status.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
}

/// <summary>Builds the <see cref="AiAudit"/> of a run and filters AI findings by confidence.</summary>
public static class AiAuditBuilder
{
    /// <summary>The block written when <c>ai.enabled</c> is false.</summary>
    public static AiAudit Disabled { get; } = new() { Enabled = false, Status = AiAuditStatus.Disabled };

    /// <summary>
    /// Builds the block. <paramref name="returned"/> counts the AI findings before the confidence filter and
    /// <paramref name="belowMinConfidence"/> those the filter dropped. With no recorded call the status is <c>failed</c> when
    /// <paramref name="pluginFailed"/> (the plugin timed out or threw) and <c>skipped</c> otherwise.
    /// </summary>
    public static AiAudit Build(AIConfig config, AiCallRecord? call, int returned, int belowMinConfidence, bool pluginFailed = false)
    {
        if (!config.Enabled)
            return Disabled;

        var counts = new AiAudit
        {
            Enabled = true,
            FindingsReturned = returned,
            FindingsKept = returned - belowMinConfidence,
            MinConfidence = config.MinConfidence,
            FindingsBelowMinConfidence = belowMinConfidence
        };
        if (call == null)
            return counts with { Status = pluginFailed ? AiAuditStatus.Failed : AiAuditStatus.Skipped };

        var cost = EstimateCost(call.Usage?.InputTokens, call.Usage?.OutputTokens, config.CostPerMillionInputTokens, config.CostPerMillionOutputTokens);
        return counts with
        {
            Status = call.Status,
            Reason = call.Reason,
            Provider = call.Provider,
            Model = call.Model,
            PromptVersion = call.PromptVersion,
            PromptSha256 = call.PromptSha256,
            InputTokens = call.Usage?.InputTokens,
            OutputTokens = call.Usage?.OutputTokens,
            CachedInputTokens = call.Usage?.CachedInputTokens,
            EstimatedCost = cost,
            Currency = cost.HasValue ? config.CostCurrency : null,
            Truncated = call.Truncated,
            Redactions = call.Redactions,
            Attempts = call.Attempts,
            ResponseFormat = call.ResponseFormat,
            ResponseFormatFallback = call.ResponseFormatFallback,
            FinishReason = call.FinishReason,
            OutputTruncated = call.OutputTruncated,
            Validation = call.Validation,
            Chain = call.Chain
        };
    }

    /// <summary>
    /// <c>(input * inputRate + output * outputRate) / 1,000,000</c>, rounded to six decimal places. Null when a token count or either
    /// rate is missing, so a cost is never invented from half the information.
    /// </summary>
    public static decimal? EstimateCost(int? inputTokens, int? outputTokens, decimal? inputRatePerMillion, decimal? outputRatePerMillion)
    {
        if (inputTokens is not { } input || outputTokens is not { } output || inputRatePerMillion is not { } inRate || outputRatePerMillion is not { } outRate)
            return null;
        return Math.Round((input * inRate + output * outRate) / 1_000_000m, 6);
    }

    /// <summary>
    /// Removes AI findings whose confidence is below <paramref name="minConfidence"/> and counts them. A finding without a confidence
    /// counts as 0. Findings from deterministic plugins and plugin-failure findings are never removed. With a threshold of 0 or less
    /// the list is returned unchanged.
    /// </summary>
    public static IReadOnlyList<Finding> DropBelowMinConfidence(IReadOnlyList<Finding> findings, double minConfidence, out int dropped)
    {
        dropped = 0;
        if (minConfidence <= 0)
            return findings;
        var kept = new List<Finding>(findings.Count);
        foreach (var finding in findings)
        {
            if (IsAiFinding(finding) && (finding.Confidence ?? 0) < minConfidence)
                dropped++;
            else
                kept.Add(finding);
        }
        return kept;
    }

    /// <summary>True for a finding an AI plugin produced, not a failure notice from the plugin runner.</summary>
    public static bool IsAiFinding(Finding finding) =>
        AIPluginNames.IsAIPlugin(finding.SourcePlugin) && finding.Rule != PluginRunner.PluginFailureRule;
}
