using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;
using ReviewHost.Core;

namespace ReviewHost.Plugins;

/// <summary>
/// Builds the <see cref="IAiChatClient"/> for the <c>ai.provider</c> of the policy. The plugin knows only this factory and the
/// interface: a new provider is one more case in <see cref="Create"/> and <see cref="GetConfigWarnings"/>, plus a builder that returns
/// a Microsoft.Extensions.AI <see cref="IChatClient"/>. A provider that is not listed is a configuration note and no AI call.
/// </summary>
public static class AiClientFactory
{
    /// <summary>The label of the Azure OpenAI and Azure AI Foundry provider (the default).</summary>
    public const string AzureOpenAi = "azure-openai";

    private const string AzureEndpointVariable = "AZURE_AI_ENDPOINT";
    private const string AzureKeyVariable = "AZURE_AI_KEY";
    private const string AzureDeploymentVariable = "AZURE_AI_DEPLOYMENT";

    /// <summary>The provider labels the factory can build.</summary>
    public static IReadOnlyList<string> SupportedProviders { get; } = [AzureOpenAi];

    /// <summary>The provider label in canonical form: trimmed and lower-case; an empty value is the default, <c>azure-openai</c>.</summary>
    public static string NormaliseProvider(string? provider) =>
        string.IsNullOrWhiteSpace(provider) ? AzureOpenAi : provider.Trim().ToLowerInvariant();

    /// <summary>True when the factory can build a client for <paramref name="provider"/>.</summary>
    public static bool IsSupportedProvider(string? provider) => SupportedProviders.Contains(NormaliseProvider(provider));

    /// <summary>
    /// The model or deployment name to call. For <c>azure-openai</c> the <c>AZURE_AI_DEPLOYMENT</c> variable, when set, takes
    /// precedence over <c>ai.model</c> (<c>ai.deployment</c>).
    /// </summary>
    public static string ResolveModel(AIConfig config)
    {
        if (NormaliseProvider(config.Provider) == AzureOpenAi)
        {
            var fromEnvironment = Environment.GetEnvironmentVariable(AzureDeploymentVariable);
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
                return fromEnvironment;
        }

        return config.Model;
    }

    /// <summary>
    /// Builds the client. Throws <see cref="AiConfigurationException"/> for an unsupported provider, a rejected <c>ai.baseUrl</c>
    /// or missing credentials; the message is safe to print.
    /// </summary>
    public static IAiChatClient Create(AiProviderConfig config)
    {
        var provider = NormaliseProvider(config.Provider);
        switch (provider)
        {
            case AzureOpenAi:
                return new MeaiAiChatClient(AzureOpenAi, BuildAzureOpenAi(config), config.Timeout);
            default:
                throw new AiConfigurationException(UnsupportedProviderMessage());
        }
    }

    /// <summary>
    /// Notes for the run when AI is enabled and cannot run as configured: an unsupported <c>ai.provider</c>, a rejected
    /// <c>ai.baseUrl</c>, or missing credentials. The host adds each as an Info <c>EIP-Config</c> finding. No note echoes a policy value.
    /// </summary>
    public static IReadOnlyList<string> GetConfigWarnings(AIConfig config) =>
        GetConfigWarnings(config, Environment.GetEnvironmentVariable);

    /// <summary>As <see cref="GetConfigWarnings(AIConfig)"/>, reading the environment variables through <paramref name="getVariable"/>.</summary>
    internal static IReadOnlyList<string> GetConfigWarnings(AIConfig config, Func<string, string?> getVariable)
    {
        var warnings = new List<string>();
        var provider = NormaliseProvider(config.Provider);
        if (!IsSupportedProvider(provider))
        {
            warnings.Add($"ai.provider: {UnsupportedProviderMessage()}; AI review skipped.");
            return warnings;
        }

        if (!string.IsNullOrWhiteSpace(config.BaseUrl) && !AiEndpointGuard.TryValidate(config.BaseUrl, config.AllowPrivateNetwork, out _, out var reason))
            warnings.Add($"ai.baseUrl: not allowed ({reason}); AI review skipped.");

        if (provider == AzureOpenAi)
        {
            // A base URL from the policy replaces the endpoint variable, so the variable is needed only without one.
            var needsEndpoint = string.IsNullOrWhiteSpace(config.BaseUrl);
            var endpointMissing = needsEndpoint && string.IsNullOrWhiteSpace(getVariable(AzureEndpointVariable));
            var keyMissing = string.IsNullOrWhiteSpace(getVariable(AzureKeyVariable));
            if (endpointMissing || keyMissing)
            {
                var names = needsEndpoint ? $"{AzureEndpointVariable} or {AzureKeyVariable}" : AzureKeyVariable;
                warnings.Add($"AI code review enabled in policy but {names} not set; plugin skipped.");
            }
        }

        return warnings;
    }

    private static string UnsupportedProviderMessage() =>
        $"the provider is not supported (supported: {string.Join(", ", SupportedProviders)})";

    private static IChatClient BuildAzureOpenAi(AiProviderConfig config)
    {
        var apiKey = config.ApiKey ?? Environment.GetEnvironmentVariable(AzureKeyVariable);
        var endpoint = config.Endpoint ?? Environment.GetEnvironmentVariable(AzureEndpointVariable);
        if (string.IsNullOrWhiteSpace(apiKey) || (string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(config.BaseUrl)))
            throw new AiConfigurationException("no AZURE_AI_ENDPOINT / AZURE_AI_KEY");

        var options = BuildClientOptions(ResolveAzureBaseUrl(config.BaseUrl, config.AllowPrivateNetwork, endpoint), config.Timeout);
        var client = new OpenAIClient(new ApiKeyCredential(apiKey), options);
        return client.GetChatClient(config.Model).AsIChatClient();
    }

    /// <summary>Slack added to the SDK network timeout, so that <see cref="MeaiAiChatClient"/> ends a call at <c>ai.timeoutSeconds</c> and the SDK limit never does first.</summary>
    internal static readonly TimeSpan NetworkTimeoutMargin = TimeSpan.FromSeconds(5);

    /// <summary>Retries the SDK makes after a 429, a 5xx response or a network error. Every attempt and every wait between attempts stays inside <c>ai.timeoutSeconds</c>, because the adapter cancels the whole call then.</summary>
    internal const int MaxSdkRetries = 2;

    /// <summary>
    /// The SDK options: the base URL; a network timeout of <paramref name="timeout"/> plus <see cref="NetworkTimeoutMargin"/> (the SDK
    /// default is 100 seconds, which would cut a longer <c>ai.timeoutSeconds</c> short); and a retry policy of at most
    /// <see cref="MaxSdkRetries"/> retries.
    /// </summary>
    internal static OpenAIClientOptions BuildClientOptions(Uri baseUrl, TimeSpan timeout) => new()
    {
        Endpoint = baseUrl,
        NetworkTimeout = (timeout > TimeSpan.Zero ? timeout : MeaiAiChatClient.FallbackTimeout) + NetworkTimeoutMargin,
        RetryPolicy = new ClientRetryPolicy(MaxSdkRetries)
    };

    /// <summary>
    /// The base URL of the Azure OpenAI v1 API: <c>ai.baseUrl</c> when set (validated by <see cref="AiEndpointGuard"/>), else the
    /// endpoint from <c>AZURE_AI_ENDPOINT</c>, with <c>/openai/v1/</c> appended unless it is already there. The deployment name travels
    /// as the model in the request, so no deployment path and no <c>api-version</c> are needed.
    /// </summary>
    internal static Uri ResolveAzureBaseUrl(string? baseUrl, bool allowPrivateNetwork, string? endpoint)
    {
        Uri uri;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            if (!AiEndpointGuard.TryValidate(baseUrl, allowPrivateNetwork, out var guarded, out var reason) || guarded == null)
                throw new AiConfigurationException($"ai.baseUrl is not allowed ({reason})");
            uri = guarded;
        }
        else
        {
            if (!Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var parsed)
                || (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp))
                throw new AiConfigurationException("AZURE_AI_ENDPOINT is not an absolute http(s) URL");
            uri = parsed;
        }

        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        var path = builder.Path.TrimEnd('/');
        if (path.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase))
        {
            // Already the v1 base URL.
        }
        else if (path.EndsWith("/openai", StringComparison.OrdinalIgnoreCase))
        {
            path += "/v1";
        }
        else
        {
            path += "/openai/v1";
        }

        builder.Path = path + "/";
        return builder.Uri;
    }
}
