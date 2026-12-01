using Microsoft.Extensions.AI;
using ReviewHost.Contracts;

namespace ReviewHost.Plugins;

/// <summary>
/// <see cref="IAiChatClient"/> over a Microsoft.Extensions.AI <see cref="IChatClient"/>. This is the only class that talks to
/// Microsoft.Extensions.AI: it sends the system prompt and the user message, asks for a JSON object, limits the output tokens, maps the
/// reported usage to <see cref="AiUsage"/> and cancels the call when <see cref="AiChatRequest.Timeout"/> passes. It never logs a prompt,
/// an endpoint or a key.
/// </summary>
internal sealed class MeaiAiChatClient : IAiChatClient
{
    /// <summary>The call timeout used when the configuration gives none (zero or less).</summary>
    internal static readonly TimeSpan FallbackTimeout = TimeSpan.FromSeconds(60);

    private readonly IChatClient _client;
    private readonly TimeSpan _defaultTimeout;

    public MeaiAiChatClient(string provider, IChatClient client, TimeSpan defaultTimeout)
    {
        Provider = provider;
        _client = client;
        _defaultTimeout = defaultTimeout > TimeSpan.Zero ? defaultTimeout : FallbackTimeout;
    }

    public string Provider { get; }

    public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens) =>
        Complete(new AiChatRequest(model, systemPrompt, userMessage, maxOutputTokens, _defaultTimeout));

    public AiChatResponse Complete(AiChatRequest request)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, request.SystemPrompt),
            new(ChatRole.User, request.UserMessage)
        };

        // JSON object mode, not a JSON schema: the prompt names the shape and the plugin parses it tolerantly.
        var options = new ChatOptions
        {
            ModelId = request.Model,
            MaxOutputTokens = request.MaxOutputTokens,
            ResponseFormat = ChatResponseFormat.Json
        };

        var timeout = request.Timeout > TimeSpan.Zero ? request.Timeout : _defaultTimeout;
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var task = _client.GetResponseAsync(messages, options, cts.Token);
            // A client that ignores the token can fault after the wait below has given up. Observe that fault so it never goes unobserved.
            _ = task.ContinueWith(
                static t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            // WaitAsync returns when the token is cancelled even if the client ignores it, so a hung call cannot outlive the timeout.
            var response = task.WaitAsync(cts.Token).GetAwaiter().GetResult();
            return new AiChatResponse(response.Text, MapUsage(response.Usage));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException($"The AI call did not finish within {timeout.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>Maps the provider-neutral usage to <see cref="AiUsage"/>. A count that is missing stays null; a count above <see cref="int.MaxValue"/> saturates.</summary>
    internal static AiUsage MapUsage(UsageDetails? usage) =>
        new(ToInt(usage?.InputTokenCount), ToInt(usage?.OutputTokenCount));

    private static int? ToInt(long? count)
    {
        if (count is not { } value)
            return null;
        return (int)Math.Clamp(value, 0L, int.MaxValue);
    }
}
