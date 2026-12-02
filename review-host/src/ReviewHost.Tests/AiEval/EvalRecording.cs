using System.Diagnostics;
using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.AiEval;

/// <summary>Prices of one provider and model per million tokens, as they stood when the recording was made.</summary>
internal sealed class EvalRates
{
    public decimal InputPerMillion { get; init; }
    public decimal OutputPerMillion { get; init; }
    public string Currency { get; init; } = "USD";
}

/// <summary>One reply of a provider with the usage and the time of the call.</summary>
internal sealed class EvalRecordedResponse
{
    public string Text { get; init; } = "";
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public int? CachedInputTokens { get; init; }
    public string? FinishReason { get; init; }
    public double LatencyMs { get; init; }
}

/// <summary>
/// The replies a provider and model gave for one case: the first reply, and the second when the first was not JSON and the plugin asked once more.
/// <c>Synthetic</c> is true for a recording that was written by hand to exercise the harness; it measures nothing about a model.
/// <c>PromptSha256</c> is set by a live run; when it is set it must equal the hash of the current prompt.
/// </summary>
internal sealed class EvalRecording
{
    public int Schema { get; init; } = 1;
    public string Case { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Model { get; init; } = "";
    public string PromptVersion { get; init; } = "";
    public string? PromptSha256 { get; init; }
    public bool Synthetic { get; init; }
    public string? RecordedOn { get; init; }
    public EvalRates? Rates { get; init; }
    public List<EvalRecordedResponse> Responses { get; init; } = new();
}

/// <summary>A recording and the file it came from.</summary>
internal sealed record LoadedRecording(EvalRecording Recording, string Path);

internal static class EvalRecordings
{
    /// <summary>The current hash of the built-in system prompt and message templates.</summary>
    public static string CurrentPromptSha256() =>
        AICodeReviewPlugin.ComputePromptSha256(AICodeReviewPlugin.GetEffectiveSystemPrompt(new AIConfig(), new ReviewContext { RepoRoot = "." }));

    /// <summary>A name that is safe as a folder or file name on every platform.</summary>
    public static string FolderName(string value)
    {
        var chars = value.Select(c => char.IsAsciiLetterOrDigit(c) || c == '.' || c == '_' || c == '-' ? c : '-').ToArray();
        return new string(chars);
    }

    public static string RelativePath(string provider, string model, string caseId) =>
        $"recordings/{FolderName(provider)}/{FolderName(model)}/{caseId}.json";

    public static IReadOnlyList<LoadedRecording> LoadAll(string root)
    {
        var folder = System.IO.Path.Combine(root, "recordings");
        var result = new List<LoadedRecording>();
        if (!Directory.Exists(folder))
            return result;

        foreach (var file in Directory.GetFiles(folder, "*.json", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal))
        {
            var recording = JsonSerializer.Deserialize<EvalRecording>(File.ReadAllText(file), EvalDataset.JsonOptions)
                ?? throw new InvalidDataException("The recording is empty: " + file);
            result.Add(new LoadedRecording(recording, file));
        }

        return result;
    }

    /// <summary>What is wrong with a recording, as one line each; empty when it can be replayed against the current prompt.</summary>
    public static IReadOnlyList<string> Validate(LoadedRecording loaded, string root, string currentPromptSha256)
    {
        var problems = new List<string>();
        var recording = loaded.Recording;
        var name = System.IO.Path.GetRelativePath(root, loaded.Path).Replace('\\', '/');

        if (recording.Schema != 1)
            problems.Add($"{name}: schema {recording.Schema} is not supported.");
        if (string.IsNullOrWhiteSpace(recording.Case) || string.IsNullOrWhiteSpace(recording.Provider) || string.IsNullOrWhiteSpace(recording.Model))
            problems.Add($"{name}: case, provider and model are required.");
        else if (!string.Equals(name, RelativePath(recording.Provider, recording.Model, recording.Case), StringComparison.Ordinal))
            problems.Add($"{name}: the path must be {RelativePath(recording.Provider, recording.Model, recording.Case)}.");
        if (!string.Equals(recording.PromptVersion, AICodeReviewPlugin.PromptVersion, StringComparison.Ordinal))
            problems.Add($"{name}: recorded with prompt version '{recording.PromptVersion}', current is '{AICodeReviewPlugin.PromptVersion}'; record it again.");
        if (recording.PromptSha256 != null && !string.Equals(recording.PromptSha256, currentPromptSha256, StringComparison.Ordinal))
            problems.Add($"{name}: recorded with another prompt (hash differs); record it again.");
        if (recording.Responses.Count is < 1 or > 2)
            problems.Add($"{name}: holds {recording.Responses.Count} replies; a case has one, or two when the first was not JSON.");
        if (recording.Rates is { } rates && (rates.InputPerMillion < 0 || rates.OutputPerMillion < 0))
            problems.Add($"{name}: a rate is negative.");
        return problems;
    }
}

/// <summary>Answers each call with the next recorded reply and makes no network call. A call beyond the recorded replies throws.</summary>
internal sealed class ReplayChatClient : IAiChatClient
{
    private readonly IReadOnlyList<EvalRecordedResponse> _responses;
    private int _next;

    public ReplayChatClient(string provider, IReadOnlyList<EvalRecordedResponse> responses)
    {
        Provider = provider;
        _responses = responses;
    }

    public string Provider { get; }

    public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens) =>
        Complete(new AiChatRequest(model, systemPrompt, userMessage, maxOutputTokens, TimeSpan.Zero));

    public AiChatResponse Complete(AiChatRequest request)
    {
        if (_next >= _responses.Count)
            throw new InvalidOperationException("The recording holds fewer replies than the pipeline asked for.");
        var reply = _responses[_next++];
        return new AiChatResponse(reply.Text, new AiUsage(reply.InputTokens, reply.OutputTokens, reply.CachedInputTokens), reply.FinishReason, request.ResponseFormat);
    }
}

/// <summary>Passes each call to another client and keeps the requests it saw and the replies it got, with the time each call took.</summary>
internal sealed class CapturingChatClient : IAiChatClient
{
    private readonly IAiChatClient _inner;

    public CapturingChatClient(IAiChatClient inner) => _inner = inner;

    public string Provider => _inner.Provider;

    public List<AiChatRequest> Requests { get; } = new();

    public List<EvalRecordedResponse> Responses { get; } = new();

    public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens) =>
        Complete(new AiChatRequest(model, systemPrompt, userMessage, maxOutputTokens, TimeSpan.Zero));

    public AiChatResponse Complete(AiChatRequest request)
    {
        Requests.Add(request);
        var clock = Stopwatch.StartNew();
        var response = _inner.Complete(request);
        clock.Stop();
        Responses.Add(new EvalRecordedResponse
        {
            Text = response.Text,
            InputTokens = response.Usage.InputTokens,
            OutputTokens = response.Usage.OutputTokens,
            CachedInputTokens = response.Usage.CachedInputTokens,
            FinishReason = response.FinishReason,
            LatencyMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1)
        });
        return response;
    }
}
