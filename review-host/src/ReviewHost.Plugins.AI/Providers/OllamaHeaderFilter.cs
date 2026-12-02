namespace ReviewHost.Plugins;

/// <summary>
/// Removes every request header that an Ollama request does not need. The OpenAI client needs a credential object and adds a bearer header for it;
/// an Ollama server needs none, so the <c>Authorization</c> header (which would only carry a placeholder) is not sent, and no key or header of another
/// source can reach the server. The headers kept are <c>User-Agent</c>, <c>Accept</c>, <c>Accept-Encoding</c>, <c>Accept-Charset</c>, <c>Connection</c>,
/// <c>Host</c>, <c>Transfer-Encoding</c>, <c>Expect</c> and the client request identifiers (<c>x-ms-client-request-id</c>, <c>x-ms-return-client-request-id</c>);
/// content headers (<c>Content-Type</c>, <c>Content-Length</c>) live on the content and are not touched.
/// </summary>
internal sealed class OllamaHeaderFilter : DelegatingHandler
{
    private static readonly string[] KeptHeaders =
        ["User-Agent", "Accept", "Accept-Encoding", "Accept-Charset", "Connection", "Host", "Transfer-Encoding", "Expect", "x-ms-client-request-id", "x-ms-return-client-request-id"];

    public OllamaHeaderFilter(HttpMessageHandler inner)
        : base(inner)
    {
    }

    /// <summary>True when <paramref name="name"/> is a header an Ollama request keeps.</summary>
    internal static bool IsKept(string name) =>
        Array.Exists(KeptHeaders, kept => string.Equals(kept, name, StringComparison.OrdinalIgnoreCase));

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
