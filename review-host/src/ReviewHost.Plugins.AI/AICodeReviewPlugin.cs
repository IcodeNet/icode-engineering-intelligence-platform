using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Plugins;

/// <summary>
/// Real AI code review plugin. Sends the redacted PR diff to the model behind <c>ai.provider</c> (built by <see cref="AiClientFactory"/>),
/// asks for a JSON object (JSON object mode, no schema) and parses the findings tolerantly. Always advisory-only.
/// Graceful degradation: returns empty findings when credentials are absent or the provider is not supported.
/// Tier 2: PR/ticket intent (PrTitle, PrBody, LinkedWorkItemSummary) is included in the user message when present.
/// The diff, the PR title, the PR body and the work-item text pass through <see cref="SecretRedactionService"/> before truncation.
/// What each call used is recorded on <see cref="ReviewContext.AiAudit"/> for the run summary.
/// </summary>
public sealed class AICodeReviewPlugin : IAIReviewPlugin
{
    public string Name => "AICodeReview";

    /// <summary>Version of the built-in system prompt and user-message templates. Change it with any edit to them.</summary>
    public const string PromptVersion = "review-v1";

    /// <summary>
    /// Input price per million tokens used only to enforce <c>ai.costBudgetPerRun</c> when the policy sets no
    /// <c>ai.costPerMillionInputTokens</c>. It is never reported as a cost.
    /// </summary>
    internal const decimal FallbackBudgetInputRatePerMillion = 2.50m;

    private readonly Func<AiProviderConfig, IAiChatClient> _clientFactory;

    public AICodeReviewPlugin() : this(AiClientFactory.Create)
    {
    }

    internal AICodeReviewPlugin(Func<AiProviderConfig, IAiChatClient> clientFactory)
    {
        _clientFactory = clientFactory;
    }

    // User-message templates. The PR content goes between the pieces; the pieces are what the prompt hash covers.
    private const string UserPlainHead = "Review the following PR diff and return findings:\n\n```diff\n";
    private const string UserContextHead = "Context (PR and linked work items):\n";
    private const string UserContextMid = "\n\nReview the following PR diff and return findings. Consider the PR intent when judging relevance of issues:\n\n```diff\n";
    private const string UserTail = "\n```";

    /// <summary>Max characters for the combined PR intent block (title + body + work items) to leave room for diff.</summary>
    private const int MaxPrIntentChars = 8192;

    private const string SystemPromptV1 = """
        You are an expert code reviewer for an engineering intelligence platform. 
        Analyze the PR diff provided and return structured findings.
        
        You MUST respond with a single JSON object only. No markdown, no explanation. Format:
        {"findings": [ {"rule": "...", "severity": "Info|Minor|Major|Blocker", "message": "...", "file": "...", "line": <int or null>, "suggestion": "...", "category": "...", "confidence": <0-1>}, ... ]}
        Use category: Security, BugRisk, Performance, Maintainability, Style. Use rule IDs like AI-Security, AI-BugRisk, etc.
        
        Focus on:
        - Security vulnerabilities (SQL injection, XSS, path traversal, hardcoded secrets)
        - Bug risks (null references, race conditions, resource leaks, off-by-one errors)
        - Performance issues (N+1 queries, unnecessary allocations, blocking async)
        - Maintainability concerns (dead code, duplicated logic, overly complex methods)
        
        Rules:
        - Only report issues you are confident about (confidence >= 0.7).
        - Use the exact file paths from the diff.
        - Line numbers should reference the new file (lines starting with +).
        - Be concise in messages; include a concrete suggestion for each finding.
        - If no issues found, return {"findings": []}.
        - Do NOT report removed lines (starting with -) as issues.
        """;

    public IReadOnlyList<Finding> Run(ReviewContext context)
    {
        if (string.IsNullOrWhiteSpace(context.UnifiedDiff))
        {
            Console.WriteLine("AICodeReview: skipped (no diff available).");
            return [];
        }

        var aiConfig = string.IsNullOrEmpty(context.PolicyPath)
            ? new AIConfig()
            : PolicyLoader.LoadAIConfig(context.PolicyPath);

        if (!aiConfig.Enabled)
        {
            Console.WriteLine("AICodeReview: disabled in policy (ai.enabled: false).");
            return [];
        }

        var deployment = AiClientFactory.ResolveModel(aiConfig);

        var secretPatterns = string.IsNullOrEmpty(context.PolicyPath)
            ? Array.Empty<SecretPattern>()
            : PolicyLoader.LoadSecretScan(context.PolicyPath).Patterns;

        IAiChatClient client;
        try
        {
            client = _clientFactory(new AiProviderConfig(
                aiConfig.Provider,
                deployment,
                TimeSpan.FromSeconds(aiConfig.TimeoutSeconds),
                aiConfig.BaseUrl,
                aiConfig.AllowPrivateNetwork));
        }
        catch (AiConfigurationException ex)
        {
            // The message is written by EIP and holds no key, endpoint or policy text.
            Console.WriteLine($"AICodeReview: skipped ({ex.Message}).");
            return [];
        }
        catch (Exception ex)
        {
            // The message of a malformed-endpoint exception can echo the endpoint, so only the type is printed.
            Console.WriteLine($"AICodeReview: client setup failed ({ex.GetType().Name}). Returning empty findings.");
            return [];
        }

        return Review(context, aiConfig, deployment, secretPatterns, client);
    }

    /// <summary>
    /// Redacts the diff and the PR context, builds the prompt, calls the client once and records the usage on
    /// <see cref="ReviewContext.AiAudit"/>. Takes no environment or policy input so that a stub client can drive it.
    /// All texts of the run share one redaction time budget (<paramref name="redactionBudget"/>, default
    /// <see cref="RedactionBudget.DefaultTotal"/>). When the diff itself is replaced by the timeout marker the call is skipped and the
    /// audit records <c>skipped</c> with <see cref="AiAuditReasons.DiffRedactionTimedOut"/>.
    /// </summary>
    internal IReadOnlyList<Finding> Review(
        ReviewContext context,
        AIConfig aiConfig,
        string deployment,
        IReadOnlyList<SecretPattern> secretPatterns,
        IAiChatClient client,
        TimeSpan? redactionBudget = null)
    {
        var tally = new AiRedactionTally();
        var budget = new RedactionBudget(redactionBudget ?? RedactionBudget.DefaultTotal);

        var diffResult = SecretRedactionService.RedactCounted(context.UnifiedDiff ?? "", secretPatterns, SecretRedactionService.DefaultMatchTimeout, budget);
        var redactedDiff = diffResult.Text;
        tally.Add(AiRedactionSource.Diff, diffResult);

        var systemPrompt = GetEffectiveSystemPrompt(aiConfig, context);
        var promptSha256 = ComputePromptSha256(systemPrompt);

        if (diffResult.Timeouts > 0)
        {
            // A diff that is only the timeout marker cannot yield a useful review, so no call is made.
            Console.WriteLine("AICodeReview: skipped (the diff could not be redacted within the time limit).");
            context.AiAudit.Record(new AiCallRecord
            {
                Status = AiAuditStatus.Skipped,
                Reason = AiAuditReasons.DiffRedactionTimedOut,
                Provider = client.Provider,
                Model = deployment,
                PromptVersion = PromptVersion,
                PromptSha256 = promptSha256,
                Truncated = false,
                Redactions = tally.ToCounts()
            });
            return [];
        }

        var estimatedInputTokens = EstimateTokens(redactedDiff) + EstimateTokens(systemPrompt);
        var estimatedInputCost = EstimateInputCost(estimatedInputTokens, aiConfig);
        if (estimatedInputCost > aiConfig.CostBudgetPerRun)
        {
            var maxChars = (int)(redactedDiff.Length * ((double)aiConfig.CostBudgetPerRun / (double)estimatedInputCost));
            var keep = Math.Min(redactedDiff.Length, Math.Max(maxChars, 500));
            redactedDiff = redactedDiff[..keep];
            tally.Truncated = true;
            Console.WriteLine($"AICodeReview: diff truncated to {keep} chars to stay within cost budget ({aiConfig.CostBudgetPerRun}).");
        }

        Console.WriteLine($"AICodeReview: using deployment '{deployment}'.");

        var prIntent = BuildPrIntentSection(context, secretPatterns, tally, budget);
        var userMessage = string.IsNullOrWhiteSpace(prIntent)
            ? UserPlainHead + redactedDiff + UserTail
            : UserContextHead + prIntent + UserContextMid + redactedDiff + UserTail;

        AiChatResponse response;
        try
        {
            response = client.Complete(new AiChatRequest(deployment, systemPrompt, userMessage, aiConfig.MaxTokens, TimeSpan.FromSeconds(aiConfig.TimeoutSeconds)));
        }
        catch (Exception ex)
        {
            // Only the exception type is printed: an SDK message can echo the request URL.
            Console.WriteLine($"AICodeReview: API call failed ({ex.GetType().Name}). Returning empty findings.");
            context.AiAudit.Record(new AiCallRecord
            {
                Status = AiAuditStatus.Failed,
                Provider = client.Provider,
                Model = deployment,
                PromptVersion = PromptVersion,
                PromptSha256 = promptSha256,
                Truncated = tally.Truncated,
                Redactions = tally.ToCounts()
            });
            return [];
        }

        Console.WriteLine($"AICodeReview: tokens used — input: {response.Usage.InputTokens?.ToString() ?? "unknown"}, output: {response.Usage.OutputTokens?.ToString() ?? "unknown"}");

        context.AiAudit.Record(new AiCallRecord
        {
            Status = AiAuditStatus.Completed,
            Provider = client.Provider,
            Model = deployment,
            PromptVersion = PromptVersion,
            PromptSha256 = promptSha256,
            Usage = response.Usage,
            Truncated = tally.Truncated,
            Redactions = tally.ToCounts()
        });

        try
        {
            return ParseFindings(StripJsonFromResponse(response.Text));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"AICodeReview: response could not be read ({ex.GetType().Name}). Returning empty findings.");
            return [];
        }
    }

    /// <summary>
    /// SHA-256 (lower-case hex) of the effective system prompt and the user-message templates. The PR content is not part of it, so
    /// two runs with the same prompts have the same hash and a repository prompt override changes it.
    /// </summary>
    internal static string ComputePromptSha256(string systemPrompt)
    {
        var material = string.Join("\n--\n", systemPrompt, UserPlainHead, UserContextHead, UserContextMid, UserTail).Replace("\r\n", "\n");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    public static IReadOnlyList<Finding> ParseFindings(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("findings", out var findingsArray))
                return [];

            var results = new List<Finding>();
            var index = 0;

            foreach (var item in findingsArray.EnumerateArray())
            {
                var rule = item.GetProperty("rule").GetString() ?? "AI-General";
                var severityStr = item.GetProperty("severity").GetString() ?? "Info";
                var message = item.GetProperty("message").GetString() ?? "";
                var file = item.GetProperty("file").GetString() ?? "";
                var category = item.GetProperty("category").GetString() ?? "AI";
                // A missing or non-numeric confidence stays null; ai.minConfidence counts null as 0.
                double? confidence = item.TryGetProperty("confidence", out var confEl) && confEl.ValueKind == JsonValueKind.Number ? confEl.GetDouble() : null;

                int? line = null;
                if (item.TryGetProperty("line", out var lineEl) && lineEl.ValueKind == JsonValueKind.Number)
                    line = lineEl.GetInt32();

                var suggestion = item.TryGetProperty("suggestion", out var sugEl) ? sugEl.GetString() : null;

                if (!Enum.TryParse<Severity>(severityStr, ignoreCase: true, out var severity))
                    severity = Severity.Info;

                results.Add(new Finding
                {
                    Id = $"AICodeReview-{index++}",
                    Severity = severity,
                    Rule = rule,
                    Message = message,
                    File = file,
                    Line = line,
                    Category = category,
                    Suggestion = suggestion,
                    Confidence = confidence
                });
            }

            return results;
        }
        catch (JsonException ex)
        {
            Console.WriteLine($"AICodeReview: failed to parse response ({ex.Message}).");
            return [];
        }
    }

    /// <summary>Strip optional markdown code fence (e.g. ```json ... ```) from model response.</summary>
    private static string StripJsonFromResponse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var t = text.Trim();
        if (t.StartsWith("```"))
        {
            var first = t.IndexOf('\n');
            if (first > 0 && t.EndsWith("```"))
                return t[(first + 1)..(t.LastIndexOf("```", StringComparison.Ordinal))].Trim();
        }
        return t;
    }

    /// <summary>
    /// Resolve system prompt: path-prefix overrides (longest match) &gt; repo systemPrompt &gt; default. The prompts are policy text,
    /// not PR content: they are sent as written and are not redacted. The policy is read from the base branch by default
    /// (<c>policy-source: base</c>), so a pull request cannot change them. They must not hold secrets.
    /// </summary>
    internal static string GetEffectiveSystemPrompt(AIConfig aiConfig, ReviewContext context)
    {
        if (aiConfig.SystemPromptOverrides.Count > 0 && context.ChangedFiles.Count > 0)
        {
            // Longest matching path prefix wins.
            var ordered = aiConfig.SystemPromptOverrides.OrderByDescending(kv => NormalizePathPrefix(kv.Key).Length).ToList();
            foreach (var (pathPrefix, prompt) in ordered)
            {
                var prefix = NormalizePathPrefix(pathPrefix);
                if (string.IsNullOrEmpty(prefix))
                    continue;
                foreach (var file in context.ChangedFiles)
                {
                    var p = NormalizePath(file);
                    if (p.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase) || string.Equals(p, prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine($"AICodeReview: using system prompt override for path prefix '{pathPrefix}'.");
                        return string.IsNullOrWhiteSpace(prompt) ? SystemPromptV1 : prompt;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(aiConfig.SystemPrompt))
        {
            Console.WriteLine("AICodeReview: using repo-level system prompt override.");
            return aiConfig.SystemPrompt!;
        }

        return SystemPromptV1;
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/').Trim();
    private static string NormalizePathPrefix(string prefix) => prefix.Replace('\\', '/').TrimEnd('/');

    /// <summary>
    /// Build PR/ticket intent section for the AI user message (title, body, linked work items). Each text passes through
    /// <see cref="SecretRedactionService"/> before it is truncated, and the replacements are counted by source in
    /// <paramref name="tally"/>. The texts share <paramref name="budget"/> when one is given. Capped at <see cref="MaxPrIntentChars"/>.
    /// </summary>
    internal static string BuildPrIntentSection(ReviewContext context, IReadOnlyList<SecretPattern> secretPatterns, AiRedactionTally? tally = null, RedactionBudget? budget = null)
    {
        string Scrub(string? text, AiRedactionSource source)
        {
            if (string.IsNullOrEmpty(text))
                return text ?? "";
            var result = SecretRedactionService.RedactCounted(text, secretPatterns, SecretRedactionService.DefaultMatchTimeout, budget);
            tally?.Add(source, result);
            return result.Text;
        }

        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(context.PrTitle))
            parts.Add($"PR title: {Truncate(Scrub(context.PrTitle, AiRedactionSource.PrTitle), 500, tally)}");

        if (!string.IsNullOrWhiteSpace(context.PrBody))
            parts.Add($"PR description:\n{Truncate(Scrub(context.PrBody, AiRedactionSource.PrBody), 4096, tally)}");

        if (context.LinkedWorkItemSummary is { } summary)
        {
            string W(string? text) => Scrub(text, AiRedactionSource.WorkItems);

            var wiLines = new List<string>();
            foreach (var p in summary.Primary)
                wiLines.Add($"  - AB#{p.Id}: {W(p.Title)} ({W(p.Type)}, {W(p.State)})");
            if (summary.Parents.Count > 0)
            {
                wiLines.Add("  Parents:");
                foreach (var p in summary.Parents.Take(5))
                    wiLines.Add($"    - AB#{p.Id}: {W(p.Title)}");
            }
            if (summary.Related.Count > 0)
            {
                wiLines.Add("  Related:");
                foreach (var r in summary.Related.Take(5))
                    wiLines.Add($"    - AB#{r.Id}: {W(r.Title)}");
            }
            if (summary.RecentComments.Count > 0)
            {
                wiLines.Add("  Recent comments:");
                foreach (var c in summary.RecentComments.Take(3))
                    wiLines.Add($"    - [{W(c.Author)}]: {Truncate(W(c.TextSnippet), 200, tally)}");
            }
            if (wiLines.Count > 0)
                parts.Add("Linked work items:\n" + string.Join("\n", wiLines));
        }

        if (parts.Count == 0) return "";

        var combined = string.Join("\n\n", parts);
        return Truncate(combined, MaxPrIntentChars, tally);
    }

    private static string Truncate(string value, int maxLength, AiRedactionTally? tally = null)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength) return value ?? "";
        if (tally != null) tally.Truncated = true;
        return value[..maxLength] + "\n[... truncated]";
    }

    private static int EstimateTokens(string text) => text.Length / 4;

    /// <summary>Estimated input cost used to enforce the per-run budget: the policy input rate, else <see cref="FallbackBudgetInputRatePerMillion"/>.</summary>
    private static decimal EstimateInputCost(int tokens, AIConfig aiConfig) =>
        tokens * ((aiConfig.CostPerMillionInputTokens ?? FallbackBudgetInputRatePerMillion) / 1_000_000m);
}

/// <summary>The text a redaction count belongs to.</summary>
internal enum AiRedactionSource
{
    Diff,
    PrTitle,
    PrBody,
    WorkItems
}

/// <summary>Counts redactions by source and notes whether anything was truncated, for one review call.</summary>
internal sealed class AiRedactionTally
{
    private int _diff, _prTitle, _prBody, _workItems, _timeouts;

    public bool Truncated { get; set; }

    public void Add(AiRedactionSource source, RedactionResult result)
    {
        var count = result.Count;
        _timeouts += result.Timeouts;
        switch (source)
        {
            case AiRedactionSource.Diff: _diff += count; break;
            case AiRedactionSource.PrTitle: _prTitle += count; break;
            case AiRedactionSource.PrBody: _prBody += count; break;
            default: _workItems += count; break;
        }
    }

    public AiRedactionCounts ToCounts() => new(_diff, _prTitle, _prBody, _workItems, _timeouts);
}
