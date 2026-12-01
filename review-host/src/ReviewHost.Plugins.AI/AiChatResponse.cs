using ReviewHost.Contracts;

namespace ReviewHost.Plugins;

/// <summary>The model's reply and the token counts the provider reported for it.</summary>
public sealed record AiChatResponse(string Text, AiUsage Usage);
