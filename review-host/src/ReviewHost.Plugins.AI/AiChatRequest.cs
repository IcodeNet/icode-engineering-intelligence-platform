namespace ReviewHost.Plugins;

/// <summary>
/// One chat completion call: the model or deployment name, the two prompts, the output token limit, the longest the call may take and how
/// the reply is constrained. It holds no credential and no endpoint.
/// </summary>
/// <param name="Model">The model or deployment name.</param>
/// <param name="SystemPrompt">The system prompt.</param>
/// <param name="UserMessage">The user message, already redacted and truncated.</param>
/// <param name="MaxOutputTokens">Upper bound for the tokens the model may generate.</param>
/// <param name="Timeout">The call is cancelled after this long. A value of zero or less means the client's own default.</param>
/// <param name="ResponseFormat">How the reply is constrained. A client that cannot honour <see cref="AiResponseFormat.JsonSchema"/> may fall back to JSON object mode and says so in <see cref="AiChatResponse"/>.</param>
public sealed record AiChatRequest(
    string Model,
    string SystemPrompt,
    string UserMessage,
    int MaxOutputTokens,
    TimeSpan Timeout,
    AiResponseFormat ResponseFormat = AiResponseFormat.JsonObject);
