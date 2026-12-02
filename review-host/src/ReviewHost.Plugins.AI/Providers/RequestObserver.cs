namespace ReviewHost.Plugins;

/// <summary>
/// Passes each request to an observer and then on to the inner handler. A test places it in front of a header filter to see the headers as the SDK
/// set them; the observer must copy what it needs, because the filter changes the request afterwards.
/// </summary>
internal sealed class RequestObserver : DelegatingHandler
{
    private readonly Action<HttpRequestMessage> _observe;

    public RequestObserver(Action<HttpRequestMessage> observe, HttpMessageHandler inner)
        : base(inner)
    {
        _observe = observe;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _observe(request);
        return base.SendAsync(request, cancellationToken);
    }
}
