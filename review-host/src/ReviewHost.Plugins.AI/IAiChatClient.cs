using System.ClientModel;
using Azure.AI.OpenAI;
using Azure.AI.OpenAI.Chat;
using OpenAI.Chat;
using ReviewHost.Contracts;

namespace ReviewHost.Plugins;

/// <summary>The model's reply and the token counts the provider reported for it.</summary>
public sealed record AiChatResponse(string Text, AiUsage Usage);

/// <summary>
/// One chat completion call, independent of the provider. Redaction, truncation and the confidence threshold happen in the host, so a
/// client only sends the prompt and reports the reply and its token usage. A stub implements it in tests so that no network call is made.
/// </summary>
public interface IAiChatClient
{
    /// <summary>A short provider label recorded in the audit block, for example <c>azure-openai</c>. Never an endpoint or a key.</summary>
    string Provider { get; }

    AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens);
}

/// <summary>Calls an Azure OpenAI or Azure AI Foundry deployment. The endpoint and key stay inside this class and are never logged.</summary>
internal sealed class AzureOpenAiChatClient : IAiChatClient
{
    private readonly AzureOpenAIClient _client;

    public AzureOpenAiChatClient(string endpoint, string apiKey)
    {
        _client = new AzureOpenAIClient(new Uri(endpoint), new ApiKeyCredential(apiKey));
    }

    public string Provider => "azure-openai";

    public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens)
    {
        var chatClient = _client.GetChatClient(model);

        var messages = new List<ChatMessage>
        {
            new SystemChatMessage(systemPrompt),
            new UserChatMessage(userMessage)
        };

        var options = new ChatCompletionOptions
        {
            // Use JSON object mode (no schema) to avoid SDK issues with strict schema on gpt-5.x models.
            // We enforce structure via system prompt and ParseFindings.
            ResponseFormat = ChatResponseFormat.CreateJsonObjectFormat(),
            MaxOutputTokenCount = maxOutputTokens
        };
#pragma warning disable AOAI001 // Evaluation-only API
        // gpt-5.x rejects max_tokens; this routes MaxOutputTokenCount → max_completion_tokens.
        // In Azure.AI.OpenAI 2.8.0-beta.1+ this uses options.Patch and no longer throws (fixed from 2.1.0 bug).
        options.SetNewMaxCompletionTokensPropertyEnabled(true);
#pragma warning restore AOAI001

        var completion = chatClient.CompleteChat(messages, options);
        var text = completion.Value.Content.Count > 0 ? completion.Value.Content[0].Text : "";
        var usage = completion.Value.Usage;
        return new AiChatResponse(text ?? "", new AiUsage(usage?.InputTokenCount, usage?.OutputTokenCount));
    }
}
