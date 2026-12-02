using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;
using ReviewHost.Core;

namespace ReviewHost.Plugins;

/// <summary>
/// Builds the <see cref="IAiChatClient"/> for the <c>ai.provider</c> of the policy. The plugin knows only this factory and the
/// interface: a new provider is one more case in <see cref="Create(AiProviderConfig)"/> and <see cref="GetConfigWarnings"/>, plus a builder that returns
/// a Microsoft.Extensions.AI <see cref="IChatClient"/>. A provider that is not listed is a configuration note and no AI call.
/// <c>openai</c> and <c>openai-compatible</c> use the same OpenAI client as <c>azure-openai</c> with another endpoint and key.
/// <c>anthropic</c> uses the official Anthropic client, which implements the same Microsoft.Extensions.AI interface.
/// <c>ollama</c> uses the same OpenAI client against the OpenAI-compatible endpoint of an Ollama server (<c>&lt;ai.baseUrl&gt;/v1/</c>), with no key.
/// </summary>
public static class AiClientFactory
{
    /// <summary>The label of the Azure OpenAI and Azure AI Foundry provider (the default).</summary>
    public const string AzureOpenAi = "azure-openai";

    /// <summary>The label of the OpenAI API provider (<c>https://api.openai.com/v1/</c>, key from <c>OPENAI_API_KEY</c>).</summary>
    public const string OpenAi = "openai";

    /// <summary>The label of any server that serves the OpenAI chat completions API at <c>ai.baseUrl</c> (key from <c>EIP_AI_API_KEY</c>, optional).</summary>
    public const string OpenAiCompatible = "openai-compatible";

    /// <summary>The label of the Anthropic Messages API provider (<c>https://api.anthropic.com</c>, key from <c>ANTHROPIC_API_KEY</c>). A hosted Claude, such as Claude on Azure AI Foundry, is reached with <c>ai.baseUrl</c> and <c>ai.allowedHosts</c>.</summary>
    public const string Anthropic = "anthropic";

    /// <summary>The label of the Ollama provider: an Ollama server reached through its OpenAI-compatible endpoint (<c>http://localhost:11434/v1/</c> without <c>ai.baseUrl</c>). It sends no key.</summary>
    public const string Ollama = "ollama";

    internal const string AnthropicKeyVariable = "ANTHROPIC_API_KEY";
    internal const string OpenAiKeyVariable = "OPENAI_API_KEY";
    internal const string CompatibleKeyVariable = "EIP_AI_API_KEY";

    /// <summary>The bearer value sent to an <c>openai-compatible</c> server when <c>EIP_AI_API_KEY</c> is not set. The SDK needs a value; a server that needs no key ignores it.</summary>
    internal const string NoKeyPlaceholder = "unused";

    internal static readonly Uri OpenAiDefaultBaseUrl = new("https://api.openai.com/v1/");

    internal static readonly Uri AnthropicDefaultBaseUrl = new("https://api.anthropic.com/");

    /// <summary>The Ollama server of the same machine. Plain http, so it is accepted only with <c>ai.allowPrivateNetwork: true</c> (see <see cref="AiEndpointGuard.TryValidateOllama"/>).</summary>
    internal static readonly Uri OllamaDefaultBaseUrl = new("http://localhost:11434/");

    internal const string AzureEndpointVariable = "AZURE_AI_ENDPOINT";
    private const string AzureKeyVariable = "AZURE_AI_KEY";
    private const string AzureDeploymentVariable = "AZURE_AI_DEPLOYMENT";

    /// <summary>The provider labels the factory can build.</summary>
    public static IReadOnlyList<string> SupportedProviders { get; } = [AzureOpenAi, OpenAi, OpenAiCompatible, Anthropic, Ollama];

    /// <summary>The provider label in canonical form: trimmed and lower-case; an empty value is the default, <c>azure-openai</c>.</summary>
    public static string NormaliseProvider(string? provider) =>
        string.IsNullOrWhiteSpace(provider) ? AzureOpenAi : provider.Trim().ToLowerInvariant();

    /// <summary>True when the factory can build a client for <paramref name="provider"/>.</summary>
    public static bool IsSupportedProvider(string? provider) => SupportedProviders.Contains(NormaliseProvider(provider));

    /// <summary>
    /// The model or deployment name to call. For <c>azure-openai</c> the <c>AZURE_AI_DEPLOYMENT</c> variable, when set, takes
    /// precedence over <c>ai.model</c> (<c>ai.deployment</c>).
    /// </summary>
    public static string ResolveModel(AIConfig config) => ResolveModel(config, Environment.GetEnvironmentVariable);

    /// <summary>As <see cref="ResolveModel(AIConfig)"/>, reading the environment variable through <paramref name="getVariable"/>.</summary>
    internal static string ResolveModel(AIConfig config, Func<string, string?> getVariable)
    {
        if (NormaliseProvider(config.Provider) == AzureOpenAi)
        {
            var fromEnvironment = getVariable(AzureDeploymentVariable);
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
                return fromEnvironment;
        }

        return config.Model;
    }

    /// <summary>
    /// Builds the client. Throws <see cref="AiConfigurationException"/> for an unsupported provider, a rejected <c>ai.baseUrl</c>
    /// or missing credentials; the message is safe to print.
    /// </summary>
    public static IAiChatClient Create(AiProviderConfig config) => Create(config, null);

    /// <summary>
    /// As <see cref="Create(AiProviderConfig)"/>; a test passes <paramref name="handler"/> to stand in for the network. A test passes
    /// <paramref name="observeBeforeFilter"/> to see each request of the <c>anthropic</c> and <c>ollama</c> clients as the SDK built it, before the
    /// header filter removes headers; the other providers have no filter and ignore it.
    /// </summary>
    internal static IAiChatClient Create(AiProviderConfig config, HttpMessageHandler? handler, Action<HttpRequestMessage>? observeBeforeFilter = null)
    {
        var provider = NormaliseProvider(config.Provider);
        switch (provider)
        {
            case AzureOpenAi:
                return new MeaiAiChatClient(AzureOpenAi, BuildAzureOpenAi(config, handler), config.Timeout);
            case OpenAi:
            case OpenAiCompatible:
                return new MeaiAiChatClient(provider, BuildOpenAiCompatible(provider, config, handler), config.Timeout);
            case Anthropic:
                return new MeaiAiChatClient(Anthropic, BuildAnthropic(config, handler, observeBeforeFilter), config.Timeout, hasJsonObjectMode: false);
            case Ollama:
                return new MeaiAiChatClient(Ollama, BuildOllama(config, handler, observeBeforeFilter), config.Timeout);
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
        // A governance key that cannot be read ends the AI review for the run, so its notes are all there is to say.
        if (config.GovernanceInvalid.Count > 0)
            return config.GovernanceInvalid.Select(AiGovernance.InvalidNote).ToList();

        var warnings = new List<string>(GetProviderWarnings(config, ResolveModel(config, getVariable), getVariable));

        if (config.MaxCostPerRun.HasValue && !AiGovernance.RatesKnown(config))
            warnings.Add("ai.maxCostPerRun: set costPerMillionInputTokens and costPerMillionOutputTokens so that a call can be priced; AI review skipped.");

        for (var i = 0; i < config.Fallback.Count; i++)
        {
            var entry = config.Fallback[i];
            var entryConfig = config with { Provider = entry.Provider, Deployment = entry.Model, BaseUrl = entry.BaseUrl, Fallback = Array.Empty<AiFallbackEntry>() };
            foreach (var warning in GetProviderWarnings(entryConfig, entry.Model, getVariable))
                warnings.Add(FallbackNote(i, warning));
        }

        return warnings;
    }

    /// <summary>True when the <c>ai.fallback</c> entry <paramref name="entry"/> has what it needs to run (a supported provider, an allowed provider, model and host, a usable endpoint and its key), judged without building a client.</summary>
    internal static bool IsConfigured(AIConfig config, AiFallbackEntry entry) => IsConfigured(config, entry, Environment.GetEnvironmentVariable);

    /// <summary>As <see cref="IsConfigured(AIConfig, AiFallbackEntry)"/>, reading the environment variables through <paramref name="getVariable"/>.</summary>
    internal static bool IsConfigured(AIConfig config, AiFallbackEntry entry, Func<string, string?> getVariable)
    {
        var entryConfig = config with { Provider = entry.Provider, Deployment = entry.Model, BaseUrl = entry.BaseUrl, Fallback = Array.Empty<AiFallbackEntry>() };
        return GetProviderWarnings(entryConfig, entry.Model, getVariable).Count == 0;
    }

    /// <summary>One note for a <c>ai.fallback</c> entry: the note of the entry's provider with its closing "skipped" words replaced by "the entry is not used".</summary>
    private static string FallbackNote(int index, string warning)
    {
        var text = warning;
        foreach (var suffix in new[] { "; AI review skipped.", "; plugin skipped." })
        {
            if (text.EndsWith(suffix, StringComparison.Ordinal))
            {
                text = text[..^suffix.Length];
                break;
            }
        }

        return $"ai.fallback[{index.ToString(System.Globalization.CultureInfo.InvariantCulture)}]: {text}; the entry is not used.";
    }

    /// <summary>
    /// The notes for one provider entry (the policy provider, or a fallback entry made into a configuration): an unsupported provider, a provider or model
    /// that <c>ai.allowedProviders</c> or <c>ai.allowedModels</c> refuses, a refused <c>ai.baseUrl</c> or host, and missing credentials.
    /// </summary>
    private static IReadOnlyList<string> GetProviderWarnings(AIConfig config, string model, Func<string, string?> getVariable)
    {
        var warnings = new List<string>();
        var provider = NormaliseProvider(config.Provider);
        if (!IsSupportedProvider(provider))
        {
            warnings.Add($"ai.provider: {UnsupportedProviderMessage()}; AI review skipped.");
            return warnings;
        }

        if (AiGovernance.CheckProviderAndModel(config, provider, model) is { } refusal)
        {
            warnings.Add(refusal.Note);
            return warnings;
        }

        if (provider == AzureOpenAi)
        {
            if (!string.IsNullOrWhiteSpace(config.BaseUrl) && !AiEndpointGuard.TryValidate(config.BaseUrl, config.AllowPrivateNetwork, config.AllowedHosts, requireAllowList: false, out _, out var azureReason))
                warnings.Add($"ai.baseUrl: not allowed ({azureReason}); AI review skipped.");

            // A base URL from the policy replaces the endpoint variable, so the variable is needed only without one; then its host is the one the call reaches.
            var needsEndpoint = string.IsNullOrWhiteSpace(config.BaseUrl);
            if (needsEndpoint && AiGovernance.CheckAzureEndpoint(getVariable(AzureEndpointVariable), config.AllowedHosts) is { } endpointRefusal)
                warnings.Add(endpointRefusal.Note);
            var endpointMissing = needsEndpoint && string.IsNullOrWhiteSpace(getVariable(AzureEndpointVariable));
            var keyMissing = string.IsNullOrWhiteSpace(getVariable(AzureKeyVariable));
            if (endpointMissing || keyMissing)
            {
                var names = needsEndpoint ? $"{AzureEndpointVariable} or {AzureKeyVariable}" : AzureKeyVariable;
                warnings.Add($"AI code review enabled in policy but {names} not set; plugin skipped.");
            }

            return warnings;
        }

        if (provider == Anthropic)
        {
            if (ModelProblem(config.Model) is { } modelProblem)
                warnings.Add($"ai.model: {modelProblem}; AI review skipped.");

            if (string.IsNullOrWhiteSpace(config.BaseUrl))
            {
                if (config.AllowedHosts is { Count: > 0 } anthropicHosts && !AiEndpointGuard.IsAllowedHost(AnthropicDefaultBaseUrl.Host, anthropicHosts))
                    warnings.Add("ai.allowedHosts: the default host of this provider is not listed; AI review skipped.");
            }
            else if (!AiEndpointGuard.TryValidate(config.BaseUrl, config.AllowPrivateNetwork, config.AllowedHosts, requireAllowList: true, out _, out var anthropicReason))
            {
                warnings.Add($"ai.baseUrl: not allowed ({anthropicReason}); AI review skipped.");
            }

            if (string.IsNullOrWhiteSpace(getVariable(AnthropicKeyVariable)))
                warnings.Add($"AI code review enabled in policy but {AnthropicKeyVariable} not set; plugin skipped.");

            return warnings;
        }

        if (provider == Ollama)
        {
            if (ModelProblem(config.Model) is { } ollamaModelProblem)
                warnings.Add($"ai.model: {ollamaModelProblem}; AI review skipped.");

            if (!AiEndpointGuard.TryValidateOllama(OllamaEndpointText(config.BaseUrl), config.AllowPrivateNetwork, config.AllowedHosts, out _, out var ollamaReason))
                warnings.Add($"ai.baseUrl: not allowed ({ollamaReason}); AI review skipped.");

            return warnings;
        }

        // openai and openai-compatible.
        if (provider == OpenAi && !string.IsNullOrWhiteSpace(config.BaseUrl))
        {
            warnings.Add("ai.baseUrl: provider openai always uses its own host; use provider openai-compatible for another host; AI review skipped.");
        }
        else if (string.IsNullOrWhiteSpace(config.BaseUrl))
        {
            if (provider == OpenAiCompatible)
                warnings.Add("ai.baseUrl: this provider needs a base URL; AI review skipped.");
            else if (config.AllowedHosts is { Count: > 0 } hosts && !AiEndpointGuard.IsAllowedHost(OpenAiDefaultBaseUrl.Host, hosts))
                warnings.Add("ai.allowedHosts: the default host of this provider is not listed; AI review skipped.");
        }
        else if (!AiEndpointGuard.TryValidate(config.BaseUrl, config.AllowPrivateNetwork, config.AllowedHosts, requireAllowList: true, out _, out var reason))
        {
            warnings.Add($"ai.baseUrl: not allowed ({reason}); AI review skipped.");
        }

        if (provider == OpenAi && string.IsNullOrWhiteSpace(getVariable(OpenAiKeyVariable)))
            warnings.Add($"AI code review enabled in policy but {OpenAiKeyVariable} not set; plugin skipped.");

        return warnings;
    }

    private static string UnsupportedProviderMessage() =>
        $"the provider is not supported (supported: {string.Join(", ", SupportedProviders)})";

    /// <summary>
    /// Why <paramref name="model"/> cannot name a Claude model, or null when it can. The provider needs <c>ai.model</c>: the value that applies
    /// when the policy sets none (<see cref="AIConfig.DefaultModel"/>) is not a model of this provider.
    /// </summary>
    internal static string? ModelProblem(string? model)
    {
        if (string.IsNullOrWhiteSpace(model) || string.Equals(model.Trim(), AIConfig.DefaultModel, StringComparison.OrdinalIgnoreCase))
            return "this provider needs a model name";
        return null;
    }

    /// <summary>
    /// The client for <c>anthropic</c>: the official Anthropic client against <see cref="ResolveAnthropicBaseUrl"/>, with the key from
    /// <c>ANTHROPIC_API_KEY</c> (required), adapted to <see cref="IChatClient"/> with <c>AsIChatClient</c>. The base URL, the key, the HTTP
    /// client (no redirects), the retries and the timeout are set here. An explicit key and an explicit base URL take precedence over the SDK's own
    /// environment variables (<c>ANTHROPIC_AUTH_TOKEN</c> is ignored when a key is passed, <c>ANTHROPIC_BASE_URL</c> when a base URL is passed;
    /// <c>AiAnthropicEnvironmentTests</c> checks both on the wire). <see cref="AnthropicHeaderFilter"/> removes any other header, such as one injected
    /// through <c>ANTHROPIC_CUSTOM_HEADERS</c>.
    /// </summary>
    private static IChatClient BuildAnthropic(AiProviderConfig config, HttpMessageHandler? handler, Action<HttpRequestMessage>? observeBeforeFilter = null)
    {
        if (ModelProblem(config.Model) is { } modelProblem)
            throw new AiConfigurationException($"ai.model: {modelProblem}");

        var apiKey = config.ApiKey ?? Environment.GetEnvironmentVariable(AnthropicKeyVariable);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new AiConfigurationException($"no {AnthropicKeyVariable}");

        var baseUrl = ResolveAnthropicBaseUrl(config.BaseUrl, config.AllowPrivateNetwork, config.AllowedHosts);
        var client = new global::Anthropic.AnthropicClient
        {
            ApiKey = apiKey.Trim(),
            BaseUrl = baseUrl.ToString(),
            HttpClient = CreateAnthropicHttpClient(handler, observeBeforeFilter),
            MaxRetries = MaxSdkRetries,
            Timeout = (config.Timeout > TimeSpan.Zero ? config.Timeout : MeaiAiChatClient.FallbackTimeout) + NetworkTimeoutMargin
        };
        return client.AsIChatClient(config.Model);
    }

    /// <summary>
    /// The base URL of the Anthropic API. Without <c>ai.baseUrl</c> it is <see cref="AnthropicDefaultBaseUrl"/>, and a non-empty
    /// <c>ai.allowedHosts</c> must name that host. With one (a hosted Claude, for example <c>https://&lt;resource&gt;.services.ai.azure.com/anthropic</c>)
    /// it must pass <see cref="AiEndpointGuard"/> and its host must be in <c>ai.allowedHosts</c>, as for <c>openai-compatible</c>. The path is kept as
    /// written and ends in a slash; a query and a fragment are dropped. The key is sent to this host only.
    /// </summary>
    internal static Uri ResolveAnthropicBaseUrl(string? baseUrl, bool allowPrivateNetwork, IReadOnlyList<string>? allowedHosts)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            if (allowedHosts is { Count: > 0 } && !AiEndpointGuard.IsAllowedHost(AnthropicDefaultBaseUrl.Host, allowedHosts))
                throw new AiConfigurationException("ai.allowedHosts does not list the default host of this provider");
            return AnthropicDefaultBaseUrl;
        }

        if (!AiEndpointGuard.TryValidate(baseUrl, allowPrivateNetwork, allowedHosts, requireAllowList: true, out var guarded, out var reason) || guarded == null)
            throw new AiConfigurationException($"ai.baseUrl is not allowed ({reason})");

        var builder = new UriBuilder(guarded) { Query = string.Empty, Fragment = string.Empty };
        builder.Path = builder.Path.TrimEnd('/') + "/";
        return builder.Uri;
    }

    /// <summary>The <c>ai.baseUrl</c> of an <c>ollama</c> entry, or the address of the Ollama server of this machine when the policy sets none.</summary>
    private static string OllamaEndpointText(string? baseUrl) =>
        string.IsNullOrWhiteSpace(baseUrl) ? OllamaDefaultBaseUrl.ToString() : baseUrl;

    /// <summary>
    /// The client for <c>ollama</c>: the OpenAI SDK against <see cref="ResolveOllamaBaseUrl"/>. The server needs no key, so no key variable is read (not even <c>EIP_AI_API_KEY</c>) and
    /// <see cref="OllamaHeaderFilter"/> removes every header that is not an ordinary request header, among them the <c>Authorization</c> header that the SDK adds for its placeholder credential: no bearer value of any kind leaves the process.
    /// </summary>
    private static IChatClient BuildOllama(AiProviderConfig config, HttpMessageHandler? handler, Action<HttpRequestMessage>? observeBeforeFilter = null)
    {
        if (ModelProblem(config.Model) is { } modelProblem)
            throw new AiConfigurationException($"ai.model: {modelProblem}");

        var options = BuildClientOptions(
            ResolveOllamaBaseUrl(config.BaseUrl, config.AllowPrivateNetwork, config.AllowedHosts),
            config.Timeout,
            Observed(new OllamaHeaderFilter(handler ?? CreateHandler()), observeBeforeFilter));
        var client = new OpenAIClient(new ApiKeyCredential(NoKeyPlaceholder), options);
        return client.GetChatClient(config.Model).AsIChatClient();
    }

    /// <summary>
    /// The base URL of the OpenAI-compatible endpoint of an Ollama server: <c>ai.baseUrl</c> (the address of the server, with or without a trailing <c>/v1</c>), or <see cref="OllamaDefaultBaseUrl"/> without one,
    /// followed by <c>/v1/</c>. It must pass <see cref="AiEndpointGuard.TryValidateOllama"/>: https, or http for a loopback host with <c>ai.allowPrivateNetwork: true</c>; a host that is not a loopback host must also be in
    /// <c>ai.allowedHosts</c>. A query and a fragment are dropped.
    /// </summary>
    internal static Uri ResolveOllamaBaseUrl(string? baseUrl, bool allowPrivateNetwork, IReadOnlyList<string>? allowedHosts)
    {
        if (!AiEndpointGuard.TryValidateOllama(OllamaEndpointText(baseUrl), allowPrivateNetwork, allowedHosts, out var guarded, out var reason) || guarded == null)
            throw new AiConfigurationException($"ai.baseUrl is not allowed ({reason})");

        var builder = new UriBuilder(guarded) { Query = string.Empty, Fragment = string.Empty };
        var path = builder.Path.TrimEnd('/');
        if (!path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            path += "/v1";
        builder.Path = path + "/";
        return builder.Uri;
    }

    private static IChatClient BuildAzureOpenAi(AiProviderConfig config, HttpMessageHandler? handler)
    {
        var apiKey = config.ApiKey ?? Environment.GetEnvironmentVariable(AzureKeyVariable);
        var endpoint = config.Endpoint ?? Environment.GetEnvironmentVariable(AzureEndpointVariable);
        if (string.IsNullOrWhiteSpace(apiKey) || (string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(config.BaseUrl)))
            throw new AiConfigurationException("no AZURE_AI_ENDPOINT / AZURE_AI_KEY");

        var options = BuildClientOptions(ResolveAzureBaseUrl(config.BaseUrl, config.AllowPrivateNetwork, endpoint, config.AllowedHosts), config.Timeout, handler);
        var client = new OpenAIClient(new ApiKeyCredential(apiKey), options);
        return client.GetChatClient(config.Model).AsIChatClient();
    }

    /// <summary>
    /// The client for <c>openai</c> and <c>openai-compatible</c>: the OpenAI SDK against <see cref="ResolveOpenAiBaseUrl"/>, with the key from
    /// <c>OPENAI_API_KEY</c> (required) or <c>EIP_AI_API_KEY</c> (optional; <see cref="NoKeyPlaceholder"/> is sent without it).
    /// </summary>
    private static IChatClient BuildOpenAiCompatible(string provider, AiProviderConfig config, HttpMessageHandler? handler)
    {
        var apiKey = config.ApiKey ?? Environment.GetEnvironmentVariable(provider == OpenAi ? OpenAiKeyVariable : CompatibleKeyVariable);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            if (provider == OpenAi)
                throw new AiConfigurationException($"no {OpenAiKeyVariable}");
            apiKey = NoKeyPlaceholder;
        }

        var options = BuildClientOptions(ResolveOpenAiBaseUrl(provider, config.BaseUrl, config.AllowPrivateNetwork, config.AllowedHosts), config.Timeout, handler);
        var client = new OpenAIClient(new ApiKeyCredential(apiKey.Trim()), options);
        return client.GetChatClient(config.Model).AsIChatClient();
    }

    /// <summary>
    /// The base URL of the OpenAI chat completions API. <c>openai</c> is always <see cref="OpenAiDefaultBaseUrl"/> (an <c>ai.baseUrl</c> is refused: another host needs <c>openai-compatible</c>); with a non-empty
    /// <c>ai.allowedHosts</c> that list must name its host. Every <c>openai-compatible</c> endpoint must pass
    /// <see cref="AiEndpointGuard"/> and have its host in <c>ai.allowedHosts</c>. The path is kept as written and ends in a slash; a query and a fragment are dropped.
    /// </summary>
    internal static Uri ResolveOpenAiBaseUrl(string provider, string? baseUrl, bool allowPrivateNetwork, IReadOnlyList<string>? allowedHosts)
    {
        if (provider == OpenAi && !string.IsNullOrWhiteSpace(baseUrl))
            throw new AiConfigurationException("ai.baseUrl is not used by provider openai; use provider openai-compatible for another host");

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            if (provider == OpenAiCompatible)
                throw new AiConfigurationException("ai.baseUrl is required for this provider");
            if (allowedHosts is { Count: > 0 } && !AiEndpointGuard.IsAllowedHost(OpenAiDefaultBaseUrl.Host, allowedHosts))
                throw new AiConfigurationException("ai.allowedHosts does not list the default host of this provider");
            return OpenAiDefaultBaseUrl;
        }

        if (!AiEndpointGuard.TryValidate(baseUrl, allowPrivateNetwork, allowedHosts, requireAllowList: true, out var guarded, out var reason) || guarded == null)
            throw new AiConfigurationException($"ai.baseUrl is not allowed ({reason})");

        var builder = new UriBuilder(guarded) { Query = string.Empty, Fragment = string.Empty };
        builder.Path = builder.Path.TrimEnd('/') + "/";
        return builder.Uri;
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
    internal static OpenAIClientOptions BuildClientOptions(Uri baseUrl, TimeSpan timeout, HttpMessageHandler? handler = null) => new()
    {
        Endpoint = baseUrl,
        NetworkTimeout = (timeout > TimeSpan.Zero ? timeout : MeaiAiChatClient.FallbackTimeout) + NetworkTimeoutMargin,
        RetryPolicy = new ClientRetryPolicy(MaxSdkRetries),
        Transport = CreateTransport(handler)
    };

    /// <summary>
    /// The HTTP handler of every client: a redirect is never followed, so a key and a diff cannot be sent on to a host the policy and the
    /// allow-list did not name. A 3xx answer is an HTTP error status like any other (the audit records <c>http-30x</c>).
    /// </summary>
    internal static HttpMessageHandler CreateHandler() => new SocketsHttpHandler { AllowAutoRedirect = false };

    /// <summary>
    /// The transport over <paramref name="handler"/> (<see cref="CreateHandler"/> when null). The HttpClient has no timeout of its own: the SDK
    /// <c>NetworkTimeout</c> and the adapter's cancellation end a call.
    /// </summary>
    private static HttpClientPipelineTransport CreateTransport(HttpMessageHandler? handler) =>
        new(CreateHttpClient(handler));

    /// <summary>The HTTP client of the Anthropic client: <see cref="CreateHttpClient"/> behind <see cref="AnthropicHeaderFilter"/>.</summary>
    internal static HttpClient CreateAnthropicHttpClient(HttpMessageHandler? handler, Action<HttpRequestMessage>? observeBeforeFilter = null) =>
        new(Observed(new AnthropicHeaderFilter(handler ?? CreateHandler()), observeBeforeFilter)) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary><paramref name="filter"/> itself, or, when a test passes <paramref name="observe"/>, a handler in front of it that shows the request before the filter runs.</summary>
    private static HttpMessageHandler Observed(DelegatingHandler filter, Action<HttpRequestMessage>? observe) =>
        observe == null ? filter : new RequestObserver(observe, filter);

    /// <summary>The HTTP client of a provider SDK: over <paramref name="handler"/> (<see cref="CreateHandler"/> when null) and with no timeout of its own.</summary>
    internal static HttpClient CreateHttpClient(HttpMessageHandler? handler) =>
        new(handler ?? CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// The base URL of the Azure OpenAI v1 API: <c>ai.baseUrl</c> when set (validated by <see cref="AiEndpointGuard"/>, and by <c>ai.allowedHosts</c> when that list is not empty), else the
    /// endpoint from <c>AZURE_AI_ENDPOINT</c> (its host must then be in a non-empty <c>ai.allowedHosts</c>, too), with <c>/openai/v1/</c> appended unless it is already there. The deployment name travels
    /// as the model in the request, so no deployment path and no <c>api-version</c> are needed.
    /// </summary>
    internal static Uri ResolveAzureBaseUrl(string? baseUrl, bool allowPrivateNetwork, string? endpoint, IReadOnlyList<string>? allowedHosts = null)
    {
        Uri uri;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            if (!AiEndpointGuard.TryValidate(baseUrl, allowPrivateNetwork, allowedHosts, requireAllowList: false, out var guarded, out var reason) || guarded == null)
                throw new AiConfigurationException($"ai.baseUrl is not allowed ({reason})");
            uri = guarded;
        }
        else
        {
            if (!Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var parsed)
                || (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp))
                throw new AiConfigurationException("AZURE_AI_ENDPOINT is not an absolute http(s) URL");
            if (allowedHosts is { Count: > 0 } && !AiEndpointGuard.IsAllowedHost(parsed.DnsSafeHost, allowedHosts))
                throw new AiConfigurationException("ai.allowedHosts does not list the host of AZURE_AI_ENDPOINT");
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
