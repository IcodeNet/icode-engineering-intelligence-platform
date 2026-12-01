using System.ClientModel;
using Anthropic.Exceptions;
using Microsoft.Extensions.AI;
using ReviewHost.Contracts;

namespace ReviewHost.Plugins;

/// <summary>
/// <see cref="IAiChatClient"/> over a Microsoft.Extensions.AI <see cref="IChatClient"/>. This is the only class that talks to
/// Microsoft.Extensions.AI: it sends the system prompt and the user message, sets the response format of the request (JSON object mode,
/// the findings schema, or none), limits the output tokens, maps the reported usage and finish reason, and cancels the call when
/// <see cref="AiChatRequest.Timeout"/> passes. A <c>json-schema</c> request that the provider answers with HTTP 400 is repeated once in JSON
/// object mode. A provider without a JSON object mode (<c>anthropic</c>) gets no format for <c>json-object</c>, and the reply records <see cref="AiResponseFormat.None"/>.
/// An HTTP error status of an SDK (the OpenAI client or the Anthropic client) becomes an <see cref="AiProviderException"/> that names the status only. It never logs a
/// prompt, an endpoint or a key.
/// </summary>
internal sealed class MeaiAiChatClient : IAiChatClient
{
    /// <summary>The call timeout used when the configuration gives none (zero or less).</summary>
    internal static readonly TimeSpan FallbackTimeout = TimeSpan.FromSeconds(60);

    private readonly IChatClient _client;
    private readonly TimeSpan _defaultTimeout;
    private readonly bool _hasJsonObjectMode;

    /// <param name="hasJsonObjectMode">True when the provider has a JSON object mode. A provider without one (Anthropic) is asked for JSON by the prompt only, and the reply records <see cref="AiResponseFormat.None"/> for a <c>json-object</c> request.</param>
    public MeaiAiChatClient(string provider, IChatClient client, TimeSpan defaultTimeout, bool hasJsonObjectMode = true)
    {
        Provider = provider;
        _client = client;
        _defaultTimeout = defaultTimeout > TimeSpan.Zero ? defaultTimeout : FallbackTimeout;
        _hasJsonObjectMode = hasJsonObjectMode;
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
        var format = !_hasJsonObjectMode && request.ResponseFormat == AiResponseFormat.JsonObject ? AiResponseFormat.None : request.ResponseFormat;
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
                catch (Exception ex) when (format == AiResponseFormat.JsonSchema && TryReadHttpFault(ex, out var status, out var body) && status == 400 && IsFormatRejection(body))
                {
                    // The provider does not accept the schema (or this model does not): ask once more for a JSON object
                    // (a provider without that mode is asked by the prompt alone).
                    format = _hasJsonObjectMode ? AiResponseFormat.JsonObject : AiResponseFormat.None;
                    fellBack = true;
                }
            }
        }
        catch (Exception ex) when (TryReadHttpFault(ex, out var status, out _))
        {
            // The SDK message can echo the request URL and the response body, so only the status leaves this class.
            throw new AiProviderException(status, attempts);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new AiTimeoutException(timeout, attempts);
        }
    }

    /// <summary>
    /// Reads the HTTP status of an error that an SDK threw for an error response: a <see cref="ClientResultException"/> of the OpenAI client or an
    /// <see cref="AnthropicApiException"/> of the Anthropic client. <paramref name="body"/> is the response body (empty when it cannot be read); it is
    /// only inspected, never kept or logged. Any other exception, a network error for example, is not an HTTP fault.
    /// </summary>
    internal static bool TryReadHttpFault(Exception ex, out int status, out string body)
    {
        switch (ex)
        {
            case ClientResultException clientResult:
                status = clientResult.Status;
                try
                {
                    body = clientResult.GetRawResponse()?.Content?.ToString() ?? "";
                }
                catch (Exception)
                {
                    body = "";
                }

                return true;
            case AnthropicApiException anthropic:
                status = (int)anthropic.StatusCode;
                body = anthropic.ResponseBody;
                return true;
            default:
                status = 0;
                body = "";
                return false;
        }
    }

    /// <summary>
    /// True when the HTTP 400 body names the response format (<c>response_format</c>, <c>json_schema</c> or, for Anthropic, <c>output_config</c>), so only a rejected format is
    /// repeated without the schema. Any other 400, such as a context-length error, is not repeated.
    /// </summary>
    internal static bool IsFormatRejection(string body) =>
        body.Contains("response_format", StringComparison.OrdinalIgnoreCase)
        || body.Contains("json_schema", StringComparison.OrdinalIgnoreCase)
        || body.Contains("output_config", StringComparison.OrdinalIgnoreCase);

    internal static bool IsFormatRejection(ClientResultException ex) =>
        TryReadHttpFault(ex, out _, out var body) && IsFormatRejection(body);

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

    /// <summary>Maps the provider-neutral usage to <see cref="AiUsage"/>, the cached input tokens (<see cref="UsageDetails.CachedInputTokenCount"/>) included. A count that is missing stays null; a count above <see cref="int.MaxValue"/> saturates.</summary>
    internal static AiUsage MapUsage(UsageDetails? usage) =>
        new(ToInt(usage?.InputTokenCount), ToInt(usage?.OutputTokenCount), ToInt(usage?.CachedInputTokenCount));

    private static int? ToInt(long? count)
    {
        if (count is not { } value)
            return null;
        return (int)Math.Clamp(value, 0L, int.MaxValue);
    }
}
