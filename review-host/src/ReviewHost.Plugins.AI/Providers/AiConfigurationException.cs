namespace ReviewHost.Plugins;

/// <summary>
/// The AI configuration cannot produce a client: an unsupported provider, a rejected <c>ai.baseUrl</c> or missing credentials.
/// The message is written by EIP and never holds a key, an endpoint or text taken from the policy, so it is safe to print.
/// </summary>
public sealed class AiConfigurationException : InvalidOperationException
{
    public AiConfigurationException(string message) : base(message)
    {
    }
}
