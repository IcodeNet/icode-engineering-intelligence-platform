using System.ClientModel;
using Microsoft.Extensions.AI;
using ReviewHost.Contracts;

namespace ReviewHost.Plugins;

/// <summary>
/// <see cref="IAiChatClient"/> over a Microsoft.Extensions.AI <see cref="IChatClient"/>. This is the only class that talks to
/// Microsoft.Extensions.AI: it sends the system prompt and the user message, sets the response format of the request (JSON object mode,
/// the findings schema, or none), limits the output tokens, maps the reported usage and finish reason, and cancels the call when
/// <see cref="AiChatRequest.Timeout"/> passes. A <c>json-schema</c> request that the provider answers with HTTP 400 is repeated once in JSON
/// object mode. An HTTP error status of the SDK becomes an <see cref="AiProviderException"/> that names the status only. It never logs a
/// prompt, an endpoint or a key.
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

        // One deadline covers every request of the call, a format fallback included.
        var timeout = request.Timeout > TimeSpan.Zero ? request.Timeout : _defaultTimeout;
        using var cts = new CancellationTokenSource(timeout);
        var format = request.ResponseFormat;
        var attempts = 0;
        var fellBack = false;
        try
        {
            while (true)
            {
                attempts++;
                try
                {
                    var response = Send(messages, request, format, cts.Token);
                    return new AiChatResponse(
                        response.Text,
                        MapUsage(response.Usage),
                        response.FinishReason?.Value?.ToLowerInvariant(),
                        format,
                        attempts,
                        fellBack);
                }
                catch (ClientResultException ex) when (format == AiResponseFormat.JsonSchema && ex.Status == 400 && IsFormatRejection(ex))
                {
                    // The provider does not accept the schema (or this model does not): ask once more for a JSON object.
                    format = AiResponseFormat.JsonObject;
                    fellBack = true;
                }
            }
        }
        catch (ClientResultException ex)
        {
            // The SDK message can echo the request URL and the response body, so only the status leaves this class.
            throw new AiProviderException(ex.Status, attempts);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new AiTimeoutException(timeout, attempts);
        }
    }

    /// <summary>
    /// True when the HTTP 400 body names the response format (<c>response_format</c> or <c>json_schema</c>), so only a rejected format is
    /// repeated in JSON object mode. Any other 400, such as a context-length error, is not repeated. The body is only inspected, never kept or logged.
    /// </summary>
    internal static bool IsFormatRejection(ClientResultException ex)
    {
        string body;
        try
        {
            body = ex.GetRawResponse()?.Content?.ToString() ?? "";
        }
        catch (Exception)
        {
            return false;
        }

        return body.Contains("response_format", StringComparison.OrdinalIgnoreCase)
            || body.Contains("json_schema", StringComparison.OrdinalIgnoreCase);
    }

    private ChatResponse Send(List<ChatMessage> messages, AiChatRequest request, AiResponseFormat format, CancellationToken token)
    {
        var options = new ChatOptions
        {
            ModelId = request.Model,
            MaxOutputTokens = request.MaxOutputTokens,
            ResponseFormat = ToChatResponseFormat(format)
        };

        var task = _client.GetResponseAsync(messages, options, token);
        // A client that ignores the token can fault after the wait below has given up. Observe that fault so it never goes unobserved.
        _ = task.ContinueWith(
            static t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        // WaitAsync returns when the token is cancelled even if the client ignores it, so a hung call cannot outlive the timeout.
        return task.WaitAsync(token).GetAwaiter().GetResult();
    }

    /// <summary>JSON object mode is <see cref="ChatResponseFormat.Json"/>; the findings schema goes as a strict JSON schema; none sends no format.</summary>
    internal static ChatResponseFormat? ToChatResponseFormat(AiResponseFormat format) => format switch
    {
        AiResponseFormat.JsonSchema => ChatResponseFormat.ForJsonSchema(AiFindingsSchema.Element, AiFindingsSchema.Name, "Code review findings"),
        AiResponseFormat.None => null,
        _ => ChatResponseFormat.Json
    };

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
