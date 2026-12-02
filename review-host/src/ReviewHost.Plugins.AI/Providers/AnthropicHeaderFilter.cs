namespace ReviewHost.Plugins;

/// <summary>
/// Removes every request header that the Anthropic client did not set for the Messages API, so a header that the runner environment injects
/// (the client reads <c>ANTHROPIC_CUSTOM_HEADERS</c> and adds its headers to every request) never leaves the process. The headers kept are
/// <c>User-Agent</c>, <c>Authorization</c>, <c>X-Api-Key</c>, <c>Anthropic-Version</c>, <c>Anthropic-Beta</c>, <c>Accept</c>, <c>Accept-Encoding</c>,
/// <c>Idempotency-Key</c> and the <c>X-Stainless-*</c> telemetry headers; content headers are not touched.
/// </summary>
internal sealed class AnthropicHeaderFilter : DelegatingHandler
{
    private static readonly string[] KeptHeaders =
        ["User-Agent", "Authorization", "X-Api-Key", "Anthropic-Version", "Anthropic-Beta", "Accept", "Accept-Encoding", "Idempotency-Key"];

    public AnthropicHeaderFilter(HttpMessageHandler inner)
        : base(inner)
    {
    }

    /// <summary>True when <paramref name="name"/> is a header the Anthropic client sets or a standard negotiation header.</summary>
    internal static bool IsKept(string name) =>
        name.StartsWith("X-Stainless-", StringComparison.OrdinalIgnoreCase)
        || Array.Exists(KeptHeaders, kept => string.Equals(kept, name, StringComparison.OrdinalIgnoreCase));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        foreach (var name in request.Headers.Select(h => h.Key).ToList())
        {
            if (!IsKept(name))
                request.Headers.Remove(name);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
