namespace ReviewHost.Plugins;

/// <summary>
/// The provider answered a request with an HTTP error status. The message names the status only, so it never holds the endpoint, a key
/// or text from the response. <see cref="Attempts"/> is the number of requests the client had sent when it gave up.
/// </summary>
/// <remarks>Status 0 is reserved for a transport fault with no HTTP response (a refused connection, a reset, a timeout). Do not use it for a parse or local error: the fallback chain treats it as a reason to try the next provider.</remarks>
public sealed class AiProviderException : Exception
{
    public AiProviderException(int status, int attempts)
        : base($"The AI provider answered HTTP {status.ToString(System.Globalization.CultureInfo.InvariantCulture)}.")
    {
        Status = status;
        Attempts = attempts;
    }

    /// <summary>The HTTP status code.</summary>
    public int Status { get; }

    /// <summary>Requests sent to the provider, counting a response-format fallback.</summary>
    public int Attempts { get; }
}
