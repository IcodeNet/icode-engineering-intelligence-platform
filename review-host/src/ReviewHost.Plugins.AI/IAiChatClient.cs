namespace ReviewHost.Plugins;

/// <summary>
/// One chat completion call, independent of the provider. Redaction, truncation and the confidence threshold happen in the host, so a
/// client only sends the prompt and reports the reply and its token usage. A stub implements it in tests so that no network call is made.
/// No SDK type crosses this interface.
/// </summary>
public interface IAiChatClient
{
    /// <summary>A short provider label recorded in the audit block, for example <c>azure-openai</c>. Never an endpoint or a key.</summary>
    string Provider { get; }

    AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens);

    /// <summary>
    /// Runs one call described by <paramref name="request"/>. The default forwards to the four-argument overload; a client that
    /// enforces <see cref="AiChatRequest.Timeout"/> implements this method itself.
    /// </summary>
    AiChatResponse Complete(AiChatRequest request) =>
        Complete(request.Model, request.SystemPrompt, request.UserMessage, request.MaxOutputTokens);
}
