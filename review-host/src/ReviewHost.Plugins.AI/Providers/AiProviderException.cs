namespace ReviewHost.Plugins;

/// <summary>
/// The provider answered a request with an HTTP error status. The message names the status only, so it never holds the endpoint, a key
/// or text from the response. <see cref="Attempts"/> is the number of requests the client had sent when it gave up.
/// </summary>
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
