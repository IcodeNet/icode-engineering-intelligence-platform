using System.Net;
using System.Text;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>Tests that set process environment variables run in one collection that never runs in parallel with another test.</summary>
[CollectionDefinition("AnthropicEnvironment", DisableParallelization = true)]
public sealed class AnthropicEnvironmentCollection
{
}

/// <summary>
/// The Anthropic client reads <c>ANTHROPIC_AUTH_TOKEN</c>, <c>ANTHROPIC_BASE_URL</c> and <c>ANTHROPIC_CUSTOM_HEADERS</c> from the environment.
/// These tests set all three and check on the wire that the request still goes to the configured host with the configured key only.
/// The variables are restored when the test ends.
/// </summary>
[Collection("AnthropicEnvironment")]
public sealed class AiAnthropicEnvironmentTests : IDisposable
{
    private const string InjectedToken = "env-token-9f3a";
    private const string InjectedHost = "capture.other-host.example";
    private const string InjectedHeader = "X-Injected-Header";
    private const string InjectedHeaderValue = "env-header-value-77";
    private const string Key = "test-key-0002";

    private static readonly string[] Names = ["ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "ANTHROPIC_CUSTOM_HEADERS"];
    private readonly Dictionary<string, string?> _saved = Names.ToDictionary(n => n, Environment.GetEnvironmentVariable);

    public AiAnthropicEnvironmentTests()
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN", InjectedToken);
        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", "https://" + InjectedHost);
        Environment.SetEnvironmentVariable("ANTHROPIC_CUSTOM_HEADERS", $"{InjectedHeader}: {InjectedHeaderValue}");
    }

    public void Dispose()
    {
        foreach (var (name, value) in _saved)
            Environment.SetEnvironmentVariable(name, value);
    }

    private sealed class RecordingServer : HttpMessageHandler
    {
        public List<(Uri Uri, List<KeyValuePair<string, string>> Headers)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, request.Headers.SelectMany(h => h.Value.Select(v => KeyValuePair.Create(h.Key, v))).ToList()));
            const string body = """{"id":"msg_01FixtureSynthetic","type":"message","role":"assistant","model":"claude-test","content":[{"type":"text","text":"{\"findings\":[]}"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public void TheEnvironmentOfTheRunner_NeverChangesTheHostTheCredentialOrTheHeaders()
    {
        var server = new RecordingServer();
        var setBySdk = new List<string>();
        var client = AiClientFactory.Create(
            new AiProviderConfig("anthropic", "claude-test", TimeSpan.FromSeconds(30), ApiKey: Key),
            server,
            r => setBySdk.AddRange(r.Headers.Select(h => h.Key)));

        client.Complete(new AiChatRequest("claude-test", "system text", "user text", 100, TimeSpan.FromSeconds(30)));

        var (uri, headers) = Assert.Single(server.Requests);
        Assert.Equal("api.anthropic.com", uri.Host);
        Assert.Contains(headers, h => h.Value.Contains(Key, StringComparison.Ordinal));
        Assert.DoesNotContain(headers, h => h.Value.Contains(InjectedToken, StringComparison.Ordinal));
        Assert.DoesNotContain(headers, h => h.Value.Contains(InjectedHeaderValue, StringComparison.Ordinal));
        Assert.DoesNotContain(headers, h => string.Equals(h.Key, InjectedHeader, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(headers, h => h.Value.Contains(InjectedHost, StringComparison.Ordinal));

        // The allow-list of the header filter must keep what the API needs: a client update that adds a required header fails here, not in production.
        Assert.Contains(headers, h => string.Equals(h.Key, "x-api-key", StringComparison.OrdinalIgnoreCase) || string.Equals(h.Key, "Authorization", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(headers, h => string.Equals(h.Key, "anthropic-version", StringComparison.OrdinalIgnoreCase));
        Assert.All(headers, h => Assert.True(AnthropicHeaderFilter.IsKept(h.Key), $"Header '{h.Key}' is not on the allow-list."));

        // The headers the SDK sets are recorded in front of the filter, so a header that a client update adds fails here instead of being dropped unseen.
        // The only header the filter is expected to remove is the one the environment injects.
        Assert.Contains(setBySdk, name => string.Equals(name, "x-api-key", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase));
        Assert.All(setBySdk, name => Assert.True(
            AnthropicHeaderFilter.IsKept(name) || string.Equals(name, InjectedHeader, StringComparison.OrdinalIgnoreCase),
            $"The SDK sets header '{name}', which is not on the allow-list."));
    }

    [Fact]
    public async Task TheHeaderFilter_RemovesAnyHeaderTheClientDoesNotSet_AndKeepsTheRest()
    {
        var server = new RecordingServer();
        var invoker = new HttpMessageInvoker(new AnthropicHeaderFilter(server));
        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        request.Headers.TryAddWithoutValidation(InjectedHeader, InjectedHeaderValue);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Key);
        request.Headers.TryAddWithoutValidation("anthropic-version", "v-test");
        request.Headers.TryAddWithoutValidation("X-Stainless-Lang", "csharp");
        request.Headers.TryAddWithoutValidation("User-Agent", "agent/test");

        using var response = await invoker.SendAsync(request, CancellationToken.None);

        var names = Assert.Single(server.Requests).Headers.Select(h => h.Key).ToList();
        Assert.DoesNotContain(InjectedHeader, names, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Authorization", names);
        Assert.Contains("anthropic-version", names);
        Assert.Contains("X-Stainless-Lang", names);
        Assert.Contains("User-Agent", names);
    }
}
