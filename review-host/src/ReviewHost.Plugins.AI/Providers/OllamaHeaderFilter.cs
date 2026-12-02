namespace ReviewHost.Plugins;

/// <summary>
/// Removes the <c>Authorization</c> header from every request to an Ollama server. The OpenAI client needs a credential object and adds a bearer header for it;
/// an Ollama server needs none, so the header (which would only carry a placeholder) is not sent, and no key of another provider can reach the server through it.
/// </summary>
internal sealed class OllamaHeaderFilter : DelegatingHandler
{
    public OllamaHeaderFilter(HttpMessageHandler inner)
        : base(inner)
    {
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove("Authorization");
        return base.SendAsync(request, cancellationToken);
    }
}
