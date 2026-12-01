namespace ReviewHost.Plugins;

/// <summary>
/// The call did not finish within its deadline. <see cref="Attempts"/> is the number of requests the client had sent when the deadline
/// passed, a response-format fallback included. The message holds no endpoint, key or response text.
/// </summary>
public sealed class AiTimeoutException : TimeoutException
{
    public AiTimeoutException(TimeSpan timeout, int attempts)
        : base($"The AI call did not finish within {timeout.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture)} seconds.")
    {
        Attempts = attempts;
    }

    /// <summary>Requests sent to the provider before the deadline passed.</summary>
    public int Attempts { get; }
}
