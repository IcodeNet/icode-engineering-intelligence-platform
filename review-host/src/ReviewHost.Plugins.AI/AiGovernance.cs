using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Plugins;

/// <summary>
/// Why the policy does not let a provider serve the review. <paramref name="Reason"/> is one of the <see cref="AiAuditReasons"/> codes; <paramref name="Note"/> is the Info
/// <c>EIP-Config</c> text. The note names the policy key and never a policy value.
/// </summary>
internal sealed record AiRefusal(string Reason, string Note);

/// <summary>
/// The governance rules of the AI review: which providers, models and hosts the policy allows (<c>ai.allowedProviders</c>, <c>ai.allowedModels</c>, <c>ai.allowedHosts</c>) and what a run
/// may cost (<c>ai.maxCostPerRun</c>). The checks run before any request is built, for the provider of the policy and for every <c>ai.fallback</c> entry, so a refused
/// provider never receives a key or a diff. A refusal is a skipped call, never a gate failure.
/// </summary>
internal static class AiGovernance
{
    /// <summary>True when <paramref name="allowedProviders"/> is empty (no restriction) or lists <paramref name="provider"/>, compared in canonical form (trimmed, without regard to case).</summary>
    internal static bool IsProviderAllowed(IReadOnlyList<string> allowedProviders, string? provider)
    {
        if (allowedProviders.Count == 0)
            return true;

        var wanted = AiClientFactory.NormaliseProvider(provider);
        foreach (var entry in allowedProviders)
        {
            if (!string.IsNullOrWhiteSpace(entry) && string.Equals(AiClientFactory.NormaliseProvider(entry), wanted, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>True when <paramref name="allowedModels"/> is empty (no restriction) or has an entry that matches <paramref name="model"/> (see <see cref="MatchesModel"/>). An empty model matches nothing.</summary>
    internal static bool IsModelAllowed(IReadOnlyList<string> allowedModels, string? model)
    {
        if (allowedModels.Count == 0)
            return true;

        var name = model?.Trim();
        if (string.IsNullOrEmpty(name))
            return false;

        foreach (var entry in allowedModels)
        {
            if (MatchesModel(entry, name))
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="entry"/> matches <paramref name="model"/> without regard to case. An entry without <c>*</c> is an exact name. An entry whose only <c>*</c> is its last character
    /// matches every model that starts with the text before it (<c>gpt-4o*</c> matches <c>gpt-4o</c> and <c>gpt-4o-mini</c>; <c>*</c> alone matches every model). A <c>*</c> anywhere else matches nothing.
    /// </summary>
    internal static bool MatchesModel(string? entry, string model)
    {
        var pattern = entry?.Trim();
        if (string.IsNullOrEmpty(pattern))
            return false;

        var star = pattern.IndexOf('*');
        if (star < 0)
            return string.Equals(pattern, model, StringComparison.OrdinalIgnoreCase);
        if (star != pattern.Length - 1)
            return false;

        return model.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The first of these that the policy refuses, or null: a governance key that cannot be read (<see cref="CheckInvalid"/>), the provider (<c>ai.allowedProviders</c>), the model
    /// (<c>ai.allowedModels</c>) and the host of the endpoint (<c>ai.allowedHosts</c>, see <see cref="CheckHost"/>). <paramref name="getVariable"/> reads <c>AZURE_AI_ENDPOINT</c> (the environment when null).
    /// </summary>
    internal static AiRefusal? Check(AIConfig config, string? provider, string? model, string? baseUrl, Func<string, string?>? getVariable = null) =>
        CheckInvalid(config)
        ?? CheckProviderAndModel(config, provider, model)
        ?? CheckHost(provider, baseUrl, config.AllowPrivateNetwork, config.AllowedHosts, AzureEndpointOf(provider, baseUrl, config.AllowedHosts, getVariable));

    /// <summary>
    /// The refusal for a governance key that the policy sets with a value that cannot be read (<see cref="AIConfig.GovernanceInvalid"/>), or null. A restriction that cannot be read is never
    /// treated as no restriction: the run makes no call. Absent and null keys are unset, and an empty list restricts nothing; neither is invalid.
    /// </summary>
    internal static AiRefusal? CheckInvalid(AIConfig config) =>
        config.GovernanceInvalid.Count == 0 ? null : new AiRefusal(AiAuditReasons.GovernanceInvalid, InvalidNote(config.GovernanceInvalid[0]));

    /// <summary>The Info note for an unreadable governance key. It names the key and never the value.</summary>
    internal static string InvalidNote(string key) =>
        key == "ai.maxCostPerRun"
            ? $"{key}: expected a number of at least 0; AI review skipped."
            : $"{key}: expected a list of names; AI review skipped.";

    /// <summary>The value of <c>AZURE_AI_ENDPOINT</c> when it decides the host of the call (<c>azure-openai</c> with no base URL and a non-empty <c>ai.allowedHosts</c>), else null.</summary>
    private static string? AzureEndpointOf(string? provider, string? baseUrl, IReadOnlyList<string> allowedHosts, Func<string, string?>? getVariable)
    {
        if (allowedHosts.Count == 0 || !string.IsNullOrWhiteSpace(baseUrl) || AiClientFactory.NormaliseProvider(provider) != AiClientFactory.AzureOpenAi)
            return null;
        return (getVariable ?? Environment.GetEnvironmentVariable)(AiClientFactory.AzureEndpointVariable);
    }

    /// <summary>The refusal of the provider or the model by the allow-lists of <paramref name="config"/>, or null.</summary>
    internal static AiRefusal? CheckProviderAndModel(AIConfig config, string? provider, string? model)
    {
        if (!IsProviderAllowed(config.AllowedProviders, provider))
            return new AiRefusal(AiAuditReasons.ProviderNotAllowed, "ai.allowedProviders: the provider is not listed; AI review skipped.");
        if (!IsModelAllowed(config.AllowedModels, model))
            return new AiRefusal(AiAuditReasons.ModelNotAllowed, "ai.allowedModels: the model is not listed; AI review skipped.");
        return null;
    }

    /// <summary>
    /// The refusal of the host that the call would reach, or null. It applies the host rules of the provider: <c>openai</c> and <c>anthropic</c> without a base URL reach their own host, which a non-empty
    /// <c>ai.allowedHosts</c> must list; <c>openai-compatible</c> and <c>anthropic</c> with a base URL need the host of that URL in the list; <c>ollama</c> needs no list for a loopback host and the exact host in the list for any other; <c>azure-openai</c> checks the host of a base URL, or without one the host of
    /// <paramref name="azureEndpoint"/> (the value of <c>AZURE_AI_ENDPOINT</c>), against a non-empty list. A base URL that the endpoint guard refuses for another reason, an unsupported provider and a missing base URL are not host refusals: the factory reports them.
    /// </summary>
    internal static AiRefusal? CheckHost(string? provider, string? baseUrl, bool allowPrivateNetwork, IReadOnlyList<string> allowedHosts, string? azureEndpoint = null)
    {
        var label = AiClientFactory.NormaliseProvider(provider);
        var hasBaseUrl = !string.IsNullOrWhiteSpace(baseUrl);
        switch (label)
        {
            case AiClientFactory.AzureOpenAi:
                return hasBaseUrl ? CheckEndpointHost(baseUrl!, allowPrivateNetwork, allowedHosts, requireList: false) : CheckAzureEndpoint(azureEndpoint, allowedHosts);
            case AiClientFactory.OpenAi:
                return hasBaseUrl ? null : CheckDefaultHost(AiClientFactory.OpenAiDefaultBaseUrl.Host, allowedHosts);
            case AiClientFactory.OpenAiCompatible:
                return hasBaseUrl ? CheckEndpointHost(baseUrl!, allowPrivateNetwork, allowedHosts, requireList: true) : null;
            case AiClientFactory.Anthropic:
                return hasBaseUrl
                    ? CheckEndpointHost(baseUrl!, allowPrivateNetwork, allowedHosts, requireList: true)
                    : CheckDefaultHost(AiClientFactory.AnthropicDefaultBaseUrl.Host, allowedHosts);
            case AiClientFactory.Ollama:
                return hasBaseUrl ? CheckOllamaHost(baseUrl!, allowPrivateNetwork, allowedHosts) : CheckDefaultHost(AiClientFactory.OllamaDefaultBaseUrl.Host, allowedHosts);
            default:
                return null;
        }
    }

    /// <summary>The refusal of the host of <c>AZURE_AI_ENDPOINT</c> by a non-empty <paramref name="allowedHosts"/>, or null. A missing or malformed endpoint is not a host refusal: the factory reports it.</summary>
    internal static AiRefusal? CheckAzureEndpoint(string? endpoint, IReadOnlyList<string> allowedHosts)
    {
        if (allowedHosts.Count == 0 || !Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return null;
        return AiEndpointGuard.IsAllowedHost(uri.DnsSafeHost, allowedHosts)
            ? null
            : new AiRefusal(AiAuditReasons.HostNotAllowed, "ai.allowedHosts: the host of AZURE_AI_ENDPOINT is not listed; AI review skipped.");
    }

    private static AiRefusal? CheckDefaultHost(string host, IReadOnlyList<string> allowedHosts)
    {
        if (allowedHosts.Count > 0 && !AiEndpointGuard.IsAllowedHost(host, allowedHosts))
            return new AiRefusal(AiAuditReasons.HostNotAllowed, "ai.allowedHosts: the default host of this provider is not listed; AI review skipped.");
        return null;
    }

    /// <summary>The refusal of the host of an <c>ollama</c> base URL by <paramref name="allowedHosts"/>, or null. A loopback host needs no list; any other host must be in it. A URL that the guard refuses for another reason is not a host refusal.</summary>
    private static AiRefusal? CheckOllamaHost(string baseUrl, bool allowPrivateNetwork, IReadOnlyList<string> allowedHosts)
    {
        if (!AiEndpointGuard.TryValidateOllamaAddress(baseUrl, allowPrivateNetwork, out var uri, out _) || uri == null)
            return null;

        if (allowedHosts.Count == 0)
            return AiEndpointGuard.IsLoopbackHost(uri.DnsSafeHost) ? null : new AiRefusal(AiAuditReasons.HostNotAllowed, "ai.allowedHosts: the list must name the host of ai.baseUrl; AI review skipped.");

        return AiEndpointGuard.IsAllowedHost(uri.DnsSafeHost, allowedHosts)
            ? null
            : new AiRefusal(AiAuditReasons.HostNotAllowed, "ai.allowedHosts: the host of ai.baseUrl is not listed; AI review skipped.");
    }

    private static AiRefusal? CheckEndpointHost(string baseUrl, bool allowPrivateNetwork, IReadOnlyList<string> allowedHosts, bool requireList)
    {
        // The guard reports an unusable URL (not https, a private address, ...) as its own refusal; only a usable URL is judged by the list.
        if (!AiEndpointGuard.TryValidate(baseUrl, allowPrivateNetwork, out var uri, out _) || uri == null)
            return null;

        if (allowedHosts.Count == 0)
            return requireList ? new AiRefusal(AiAuditReasons.HostNotAllowed, "ai.allowedHosts: the list must name the host of ai.baseUrl; AI review skipped.") : null;

        return AiEndpointGuard.IsAllowedHost(uri.DnsSafeHost, allowedHosts)
            ? null
            : new AiRefusal(AiAuditReasons.HostNotAllowed, "ai.allowedHosts: the host of ai.baseUrl is not listed; AI review skipped.");
    }

    /// <summary>True when the policy sets both cost rates, which <c>ai.maxCostPerRun</c> needs to price a call.</summary>
    internal static bool RatesKnown(AIConfig config) =>
        config.CostPerMillionInputTokens.HasValue && config.CostPerMillionOutputTokens.HasValue;

    /// <summary>
    /// The most one call can cost: <paramref name="estimatedInputTokens"/> at the input rate plus <c>ai.maxTokens</c> at the output rate. Requires <see cref="RatesKnown"/>.
    /// Retries inside the provider SDK are not counted, so a provider can bill more than this.
    /// </summary>
    internal static decimal EstimateCallCost(AIConfig config, int estimatedInputTokens) =>
        (Math.Max(0, estimatedInputTokens) * config.CostPerMillionInputTokens!.Value + (decimal)Math.Max(0, config.MaxTokens) * config.CostPerMillionOutputTokens!.Value) / 1_000_000m;

    /// <summary>
    /// What a call that returned <paramref name="usage"/> cost. A token count the provider did not report is replaced by its estimate (the input estimate, or <c>ai.maxTokens</c> for the output),
    /// so a missing count never lowers the total. Requires <see cref="RatesKnown"/>.
    /// </summary>
    internal static decimal ActualCallCost(AIConfig config, AiUsage? usage, int estimatedInputTokens)
    {
        var input = usage?.InputTokens ?? estimatedInputTokens;
        var output = usage?.OutputTokens ?? config.MaxTokens;
        return (Math.Max(0, input) * config.CostPerMillionInputTokens!.Value + (decimal)Math.Max(0, output) * config.CostPerMillionOutputTokens!.Value) / 1_000_000m;
    }

    /// <summary>
    /// True when the failure of a call lets the next <c>ai.fallback</c> entry run: a timeout, a network failure (<see cref="HttpRequestException"/>, <see cref="IOException"/>,
    /// <see cref="System.Net.Sockets.SocketException"/>, also as the inner exception of another), an HTTP 429 or an HTTP 5xx status, or a provider error without an HTTP status. Any other HTTP status (a
    /// 400 for a bad request, 401 or 403 for a rejected key, 404) is a configuration or content fault that another provider would not cure, and any other exception (a bug of this host, a
    /// <see cref="NullReferenceException"/> or a parse error for example) says nothing about the provider: both end the run with the reason of the failure.
    /// </summary>
    internal static bool IsFallbackTrigger(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            switch (current)
            {
                case AiProviderException provider:
                    return provider.Status <= 0 || provider.Status == 429 || (provider.Status >= 500 && provider.Status <= 599);
                case TimeoutException:
                case HttpRequestException:
                case IOException:
                case System.Net.Sockets.SocketException:
                    return true;
            }
        }

        return false;
    }
}
