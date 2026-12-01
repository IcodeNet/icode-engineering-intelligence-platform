using ReviewHost.Contracts;

namespace ReviewHost.Plugins;

/// <summary>
/// The model's reply and what is known about the call. <paramref name="FinishReason"/> is the provider's reason in lower case (null when it gave none),
/// <paramref name="ResponseFormat"/> the format of the call that produced the reply, <paramref name="Attempts"/> the requests the client sent and
/// <paramref name="ResponseFormatFallback"/> whether the client repeated a <c>json-schema</c> request in JSON object mode.
/// </summary>
public sealed record AiChatResponse(
    string Text,
    AiUsage Usage,
    string? FinishReason = null,
    AiResponseFormat ResponseFormat = AiResponseFormat.JsonObject,
    int Attempts = 1,
    bool ResponseFormatFallback = false)
{
    /// <summary>True when the provider stopped the reply at the output token limit, so the text may end in the middle of the JSON.</summary>
    public bool HitOutputLimit => string.Equals(FinishReason, "length", StringComparison.OrdinalIgnoreCase);
}
