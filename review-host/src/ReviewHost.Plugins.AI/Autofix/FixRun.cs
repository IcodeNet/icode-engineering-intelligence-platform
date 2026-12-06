using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Plugins.Autofix;

/// <summary>What one fix run is asked to do: the findings of the head commit's review run, the ids to fix (or all), the head checkout and the base policy's AI settings.</summary>
public sealed record FixRunRequest
{
    /// <summary>The root of the head checkout. Files are read from it as data; nothing in it is run.</summary>
    public required string CheckoutRoot { get; init; }

    /// <summary>Every finding of the review run, each with its v2 fingerprint as <see cref="Finding.Id"/>. A secret finding among them makes a nearby finding ineligible.</summary>
    public required IReadOnlyList<Finding> Findings { get; init; }

    /// <summary>The finding ids (v2 fingerprints) to fix, in order; null asks for every finding of the run.</summary>
    public IReadOnlyList<string>? FindingIds { get; init; }

    /// <summary>The <c>ai</c> section of the base commit's effective policy.</summary>
    public required AIConfig Ai { get; init; }

    /// <summary>The <c>secretScan.patterns</c> of the same policy; every text is redacted with them before a request is built.</summary>
    public IReadOnlyList<SecretPattern> SecretPatterns { get; init; } = Array.Empty<SecretPattern>();

    public FixLimits Limits { get; init; } = new();
}

/// <summary>The result for one requested finding. <see cref="Status"/> is <c>accepted</c> (with <see cref="Patch"/>) or <c>rejected</c> (with <see cref="Reason"/>).</summary>
public sealed record FixFindingResult
{
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";

    public required string FindingId { get; init; }
    public required string Status { get; init; }

    /// <summary>A reason code of <see cref="FixReasons"/>; null when accepted.</summary>
    public string? Reason { get; init; }

    /// <summary>A short detail written by EIP; never reply text.</summary>
    public string? Detail { get; init; }

    public string? Rule { get; init; }
    public string? File { get; init; }
    public int? Line { get; init; }
    public int ChangedLines { get; init; }

    /// <summary>The validated unified diff; set only when accepted.</summary>
    public string? Patch { get; init; }
}

/// <summary>
/// The AI record of a fix run, with the meaning of the fields of the <c>Ai</c> block of <c>run-summary.json</c>. It never holds the endpoint, the key or the prompt.
/// <see cref="Redactions"/> counts the values replaced in the finding texts and code excerpts before any request was built.
/// </summary>
public sealed record FixAiRecord
{
    /// <summary><c>disabled</c>, <c>skipped</c> (no call made), <c>completed</c> (at least one call returned a reply) or <c>failed</c> (every call failed).</summary>
    public string Status { get; init; } = AiAuditStatus.Skipped;

    /// <summary>An <c>AiAuditReasons</c> code: why no call was made, why calls stopped (<c>cost-cap</c>, <c>deadline</c>) or why the last call failed; null otherwise.</summary>
    public string? Reason { get; init; }

    public string? Provider { get; init; }
    public string? Model { get; init; }
    public string PromptVersion { get; init; } = FixPromptBuilder.PromptVersion;
    public string PromptSha256 { get; init; } = FixPromptBuilder.PromptSha256;

    /// <summary>Requests sent to the provider, failed ones included.</summary>
    public int Calls { get; init; }

    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public decimal? EstimatedCost { get; init; }
    public string? Currency { get; init; }
    public int Redactions { get; init; }

    /// <summary>Always null: the fix run calls only the provider of the policy and does not try <c>ai.fallback</c> entries.</summary>
    public IReadOnlyList<AiChainEntry>? Chain { get; init; }
}

/// <summary>The outcome of a fix run: <c>completed</c>, or <c>refused</c> with a reason before any call, plus one result per requested finding.</summary>
public sealed record FixRunResult(string Status, string? Reason, IReadOnlyList<FixFindingResult> Findings, FixAiRecord Ai)
{
    public const string Completed = "completed";
    public const string Refused = "refused";
}

/// <summary>Reason codes of a refused fix run (<see cref="FixRunResult.Reason"/>), besides the <c>AiAuditReasons</c> of a governance refusal.</summary>
public static class FixRunReasons
{
    /// <summary>None of the requested findings is eligible, so no request is built.</summary>
    public const string NoEligibleFinding = "no-eligible-finding";

    /// <summary><c>ai.enabled</c> is false in the base policy.</summary>
    public const string AiDisabled = "ai-disabled";

    /// <summary>The policy was not read from the base commit (<c>EIP_POLICY_SOURCE</c> is not <c>base</c>), or a policy layer was refused.</summary>
    public const string PolicyNotBase = "policy-not-base";

    /// <summary><c>findings.json</c> is missing, too large, not JSON or of a schema major other than 1.</summary>
    public const string FindingsUnreadable = "findings-unreadable";

    /// <summary>The head SHA given on the command line is not the head SHA of the <c>findings.json</c> run.</summary>
    public const string HeadMoved = "head-moved";

    /// <summary><c>ai.enabled</c> is true but <c>ai.autofix.enabled</c> is not true in the effective policy, so the AI fix command is off.</summary>
    public const string AutofixDisabled = "autofix-disabled";

    /// <summary>The effective policy has no secret patterns, so redaction could not clean the code before it is sent; no call is made.</summary>
    public const string NoSecretPatterns = "no-secret-patterns";
}

/// <summary>
/// Runs the fix proposal contract for the requested findings (<c>docs/design/ai-autofix.md</c>, step 3a): eligibility against every finding of the run,
/// the redacted <c>fix-v1</c> prompt per finding, one call per finding through the provider-neutral client under the policy's governance (allow-lists, host
/// check, <c>ai.maxCostPerRun</c> and one <c>ai.timeoutSeconds</c> deadline for the run), the strict reply parser and diff validator, and the run caps.
/// It writes nothing and runs nothing from the checkout. A run with no eligible finding is refused before a client is built.
/// </summary>
public sealed class FixRunner
{
    /// <summary>The most calls one run makes; the findings after it are rejected with <see cref="FixReasons.CapExceeded"/>.</summary>
    public const int MaxCallsPerRun = 20;

    private readonly Func<AiProviderConfig, IAiChatClient> _clientFactory;
    private readonly Func<string, string?> _getVariable;

    public FixRunner() : this(AiClientFactory.Create)
    {
    }

    /// <param name="clientFactory">Builds the client of the policy's provider; a test passes a fake so that no network call is made.</param>
    /// <param name="getVariable">Reads environment variables (the Azure deployment and endpoint); defaults to the process environment.</param>
    public FixRunner(Func<AiProviderConfig, IAiChatClient> clientFactory, Func<string, string?>? getVariable = null)
    {
        _clientFactory = clientFactory;
        _getVariable = getVariable ?? Environment.GetEnvironmentVariable;
    }

    public FixRunResult Run(FixRunRequest request)
    {
        // One ai.timeoutSeconds deadline covers the whole run, the eligibility pass included.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var ai = request.Ai;
        var limits = request.Limits;
        var model = AiClientFactory.ResolveModel(ai, _getVariable);
        var record = new FixAiRecord
        {
            Status = ai.Enabled ? AiAuditStatus.Skipped : AiAuditStatus.Disabled,
            Provider = Label(AiClientFactory.NormaliseProvider(ai.Provider)),
            Model = Label(model)
        };

        // Select the requested findings and check each for eligibility against every finding of the run.
        var byId = new Dictionary<string, Finding>(StringComparer.Ordinal);
        foreach (var finding in request.Findings)
        {
            if (!string.IsNullOrEmpty(finding.Id))
                byId.TryAdd(finding.Id, finding);
        }
        var ids = (request.FindingIds ?? byId.Keys.ToList()).Distinct(StringComparer.Ordinal).ToList();
        var results = new FixFindingResult?[ids.Count];
        var eligible = new List<(int Index, Finding Finding)>();
        for (var i = 0; i < ids.Count; i++)
        {
            if (!byId.TryGetValue(ids[i], out var finding))
            {
                results[i] = new FixFindingResult { FindingId = ids[i], Status = FixFindingResult.Rejected, Reason = FixReasons.FindingNotFound, Detail = "the id is not in findings.json" };
                continue;
            }
            if (FixEligibility.Check(finding, request.Findings, limits) is { } refusal)
                results[i] = Reject(finding, refusal, null);
            else
                eligible.Add((i, finding));
        }

        FixRunResult Refuse(string reason, FixAiRecord refusedRecord, string findingReason, string detail)
        {
            foreach (var (index, finding) in eligible)
                results[index] = Reject(finding, findingReason, detail);
            return new FixRunResult(FixRunResult.Refused, reason, Done(results), refusedRecord);
        }

        if (eligible.Count == 0)
            return new FixRunResult(FixRunResult.Refused, FixRunReasons.NoEligibleFinding, Done(results), record);
        if (!ai.Enabled)
            return Refuse(FixRunReasons.AiDisabled, record, FixReasons.NotCalled, "ai.enabled is false");
        if (AiGovernance.Check(ai, ai.Provider, model, ai.BaseUrl, _getVariable) is { } governance)
            return Refuse(governance.Reason, record with { Reason = governance.Reason }, FixReasons.NotCalled, governance.Reason);
        var capped = ai.MaxCostPerRun.HasValue;
        if (capped && !AiGovernance.RatesKnown(ai))
            return Refuse(AiAuditReasons.CostRatesMissing, record with { Reason = AiAuditReasons.CostRatesMissing }, FixReasons.NotCalled, AiAuditReasons.CostRatesMissing);

        var timeout = TimeSpan.FromSeconds(ai.TimeoutSeconds);
        IAiChatClient client;
        try
        {
            client = _clientFactory(new AiProviderConfig(ai.Provider, model, timeout, ai.BaseUrl, ai.AllowPrivateNetwork, AllowedHosts: ai.AllowedHosts));
        }
        catch (Exception ex)
        {
            // Only the type is printed: the message of a malformed-endpoint exception can echo the endpoint.
            Console.WriteLine($"EIP fix: the AI client could not be set up ({ex.GetType().Name}).");
            return Refuse(AiAuditReasons.NotConfigured, record with { Reason = AiAuditReasons.NotConfigured }, FixReasons.NotCalled, AiAuditReasons.NotConfigured);
        }
        record = record with { Provider = Label(client.Provider) };

        var acceptedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int total = 0, calls = 0, completed = 0, failed = 0, redactions = 0;
        int? inputTokens = null, outputTokens = null;
        var spent = 0m;
        string? stopReason = null, failReason = null;

        foreach (var (index, finding) in eligible)
        {
            var file = finding.File.Trim();
            if (stopReason != null)
            {
                results[index] = Reject(finding, stopReason == AiAuditReasons.CostCap ? FixReasons.CostCap : FixReasons.NotCalled, stopReason);
                continue;
            }
            if (acceptedFiles.Contains(file))
            {
                results[index] = Reject(finding, FixReasons.OneFixPerFile, "another finding of the run fixes this file");
                continue;
            }
            if (acceptedFiles.Count >= limits.MaxFiles || total >= limits.MaxChangedLines)
            {
                results[index] = Reject(finding, FixReasons.CapExceeded, "run cap reached before the call");
                continue;
            }
            if (calls >= MaxCallsPerRun)
            {
                results[index] = Reject(finding, FixReasons.CapExceeded, "call cap reached");
                continue;
            }

            if (ReadContent(request.CheckoutRoot, file, out var content) is { } readReason)
            {
                results[index] = Reject(finding, readReason.Reason, readReason.Detail);
                continue;
            }

            var built = FixPromptBuilder.Build(finding, content, request.SecretPatterns, limits, request.Findings);
            if (built.Prompt is not { } prompt)
            {
                results[index] = Reject(finding, built.Refusal ?? FixReasons.RedactionFailed, null);
                continue;
            }
            redactions += prompt.Redactions;

            var estimatedInputTokens = (prompt.SystemPrompt.Length + prompt.UserMessage.Length) / 4;
            if (capped && spent + AiGovernance.EstimateCallCost(ai, estimatedInputTokens) > ai.MaxCostPerRun!.Value)
            {
                stopReason = AiAuditReasons.CostCap;
                results[index] = Reject(finding, FixReasons.CostCap, AiAuditReasons.CostCap);
                continue;
            }
            var left = timeout - clock.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                stopReason = AiAuditReasons.Deadline;
                results[index] = Reject(finding, FixReasons.NotCalled, AiAuditReasons.Deadline);
                continue;
            }

            AiChatResponse response;
            calls++;
            try
            {
                response = client.Complete(new AiChatRequest(model, prompt.SystemPrompt, prompt.UserMessage, ai.MaxTokens, left, AiResponseFormat.JsonObject));
            }
            catch (Exception ex)
            {
                var reason = Classify(ex);
                failed++;
                failReason = reason;
                // A call that timed out may still be billed, so it counts at its estimate.
                if (capped && reason == AiAuditReasons.Timeout)
                    spent += AiGovernance.EstimateCallCost(ai, estimatedInputTokens);
                Console.WriteLine($"EIP fix: a call failed ({ex.GetType().Name}).");
                results[index] = Reject(finding, FixReasons.CallFailed, reason);
                continue;
            }

            completed++;
            inputTokens = Sum(inputTokens, response.Usage.InputTokens);
            outputTokens = Sum(outputTokens, response.Usage.OutputTokens);
            if (capped)
                spent += AiGovernance.ActualCallCost(ai, response.Usage, estimatedInputTokens);

            // The existing contract validates the reply for this finding alone; the run caps and the rule of one fix per file are applied below, in the order of the findings.
            var outcome = FixProposal.Evaluate(new[] { new FixTarget(finding, content) }, response.Text, limits).Single();
            if (outcome.Status != FixOutcome.Accepted)
            {
                results[index] = Reject(finding, outcome.Reason ?? FixReasons.NoPatch, outcome.Detail, outcome.ChangedLines);
                continue;
            }
            var path = outcome.Path ?? file;
            if (acceptedFiles.Contains(path))
            {
                results[index] = Reject(finding, FixReasons.OneFixPerFile, "another finding of the run fixes this file", outcome.ChangedLines);
                continue;
            }
            if (acceptedFiles.Count + 1 > limits.MaxFiles || total + outcome.ChangedLines > limits.MaxChangedLines)
            {
                results[index] = Reject(finding, FixReasons.CapExceeded, "run cap", outcome.ChangedLines);
                continue;
            }
            // fix-proposals.json writes paths with invisible and control characters removed; a path that would change is not proposed, so the written path is the patched one.
            if (!string.Equals(FixArtefactWriter.Clean(path, FixArtefactWriter.MaxTextLength), path, StringComparison.Ordinal))
            {
                results[index] = Reject(finding, FixReasons.UnsafeCharacter, "the path holds an invisible character or is too long", outcome.ChangedLines);
                continue;
            }
            acceptedFiles.Add(path);
            total += outcome.ChangedLines;
            results[index] = new FixFindingResult
            {
                FindingId = finding.Id,
                Status = FixFindingResult.Accepted,
                Rule = finding.Rule,
                File = path,
                Line = finding.Line,
                ChangedLines = outcome.ChangedLines,
                Patch = outcome.Patch
            };
        }

        var cost = AiAuditBuilder.EstimateCost(inputTokens, outputTokens, ai.CostPerMillionInputTokens, ai.CostPerMillionOutputTokens);
        record = record with
        {
            Status = completed > 0 ? AiAuditStatus.Completed : failed > 0 ? AiAuditStatus.Failed : AiAuditStatus.Skipped,
            Reason = stopReason ?? failReason,
            Calls = calls,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            EstimatedCost = cost,
            Currency = cost.HasValue ? ai.CostCurrency : null,
            Redactions = redactions
        };
        return new FixRunResult(FixRunResult.Completed, null, Done(results), record);
    }

    /// <summary>
    /// Reads the finding's file from the checkout as text, or returns why it cannot be: a path outside the checkout by spelling or by final target, a symbolic link
    /// anywhere on the path, a missing file, or one that is not a regular file or is over the size limit.
    /// </summary>
    private static (string Reason, string Detail)? ReadContent(string root, string file, out string content)
    {
        // FixEligibility has already checked the spelling of the path (FixPaths.IsContained). SafeFileReader refuses a path that leaves the root and a symbolic
        // link or reparse point on any component, so the final target of a file it reads is inside the checkout and no second containment check is needed.
        content = "";
        var read = SafeFileReader.ReadText(root, file);
        switch (read.Status)
        {
            case SafeReadStatus.Ok:
                break;
            case SafeReadStatus.SymbolicLink:
                return (FixReasons.Symlink, "the path is or passes through a symbolic link");
            case SafeReadStatus.OutsideRepository:
                return (FixReasons.PathOutsideCheckout, "the path leaves the checkout");
            case SafeReadStatus.Missing:
                return (FixReasons.FileNotInPr, "the file is not in the checkout");
            default:
                return (FixReasons.FileUnreadable, "the file is not a regular file or is over the size limit");
        }
        content = read.Text;
        return null;
    }

    private static IReadOnlyList<FixFindingResult> Done(FixFindingResult?[] results) => results.Select(result => result!).ToList();

    private static FixFindingResult Reject(Finding finding, string reason, string? detail, int changedLines = 0) => new()
    {
        FindingId = finding.Id,
        Status = FixFindingResult.Rejected,
        Reason = reason,
        Detail = detail,
        Rule = finding.Rule,
        File = finding.File,
        Line = finding.Line,
        ChangedLines = changedLines
    };

    /// <summary>The reason code of a failed call. Only the exception type and, for an HTTP error, its status are used: a message can echo the endpoint.</summary>
    private static string Classify(Exception ex) => ex switch
    {
        AiProviderException provider when provider.Status <= 0 => AiAuditReasons.ProviderError,
        AiProviderException provider => AiAuditReasons.ForHttpStatus(provider.Status),
        TimeoutException => AiAuditReasons.Timeout,
        _ => AiAuditReasons.ProviderError
    };

    /// <summary>A policy value or provider label for the record: control characters removed and long text cut.</summary>
    private static string Label(string? value) => PolicyLoader.SanitiseForMessage(value);

    private static int? Sum(int? first, int? second)
    {
        if (first is null && second is null)
            return null;
        return (int)Math.Min((long)(first ?? 0) + (second ?? 0), int.MaxValue);
    }
}
