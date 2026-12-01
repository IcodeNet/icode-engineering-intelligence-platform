namespace ReviewHost.Plugins;

/// <summary>
/// What <see cref="AiClientFactory"/> needs to build a client: the provider label, the model or deployment name, the call timeout and
/// the policy endpoint settings. <paramref name="Endpoint"/> and <paramref name="ApiKey"/> are normally null and read from the
/// provider's environment variables (for <c>azure-openai</c>, <c>AZURE_AI_ENDPOINT</c> and <c>AZURE_AI_KEY</c>; for <c>openai</c>,
/// <c>OPENAI_API_KEY</c>; for <c>openai-compatible</c>, <c>EIP_AI_API_KEY</c>); a value here takes precedence, which tests use so that they
/// touch no environment.
/// </summary>
/// <param name="Provider">The <c>ai.provider</c> value.</param>
/// <param name="Model">The model or deployment name.</param>
/// <param name="Timeout">The longest one call may take.</param>
/// <param name="BaseUrl">The <c>ai.baseUrl</c> override, validated by <see cref="AiEndpointGuard"/>; null when the policy sets none.</param>
/// <param name="AllowPrivateNetwork">The <c>ai.allowPrivateNetwork</c> value.</param>
/// <param name="Endpoint">The service endpoint; null reads it from the environment.</param>
/// <param name="ApiKey">The API key; null reads it from the environment.</param>
/// <param name="AllowedHosts">The <c>ai.allowedHosts</c> list: host names <paramref name="BaseUrl"/> may name. <c>openai-compatible</c> needs the host of its base URL in it.</param>
public sealed record AiProviderConfig(
    string Provider,
    string Model,
    TimeSpan Timeout,
    string? BaseUrl = null,
    bool AllowPrivateNetwork = false,
    string? Endpoint = null,
    string? ApiKey = null,
    IReadOnlyList<string>? AllowedHosts = null)
{
    /// <summary>Names the provider and model only, so a log line or an assertion message never carries the key.</summary>
    public override string ToString() => $"AiProviderConfig {{ Provider = {Provider}, Model = {Model} }}";
}
