using System.Net;
using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>
/// The <c>ollama</c> provider reads no key variable. Every key variable of the other providers is set to a synthetic value, and the tests check on the wire that no request to the Ollama
/// server carries an <c>Authorization</c> header or any of those values, and that the hosted provider before it in a chain still receives only its own key. The variables are restored when
/// a test ends. The tests run in the collection of the fallback key tests, which never runs in parallel with another test.
/// </summary>
[Collection("AiChainEnvironment")]
public sealed class AiOllamaEnvironmentTests : IDisposable
{
    private const string OpenAiKey = "synthetic-openai-key-1101";
    private const string AnthropicKey = "synthetic-anthropic-key-1102";
    private const string CompatibleKey = "synthetic-compatible-key-1103";
    private const string AzureKey = "synthetic-azure-key-1104";

    private const string Diff = "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -0,0 +1,2 @@\n+var x = 1;\n+var y = 2;\n";

    private static readonly string[] Names = ["OPENAI_API_KEY", "ANTHROPIC_API_KEY", "EIP_AI_API_KEY", "AZURE_AI_KEY", "AZURE_AI_ENDPOINT", "AZURE_AI_DEPLOYMENT"];
    private readonly Dictionary<string, string?> _saved = Names.ToDictionary(n => n, Environment.GetEnvironmentVariable);

    public AiOllamaEnvironmentTests()
    {
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", OpenAiKey);
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", AnthropicKey);
        Environment.SetEnvironmentVariable("EIP_AI_API_KEY", CompatibleKey);
        Environment.SetEnvironmentVariable("AZURE_AI_KEY", AzureKey);
        Environment.SetEnvironmentVariable("AZURE_AI_ENDPOINT", null);
        Environment.SetEnvironmentVariable("AZURE_AI_DEPLOYMENT", null);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _saved)
            Environment.SetEnvironmentVariable(name, value);
    }

    private sealed record Seen(string Host, List<KeyValuePair<string, string>> Headers, string Body);

    /// <summary>Answers every request to the failing host with HTTP 503 (no wait between the SDK's retries) and every other request with a valid reply, and records the headers and the body.</summary>
    private sealed class Router : HttpMessageHandler
    {
        private readonly string? _failingHost;

        public Router(string? failingHost) => _failingHost = failingHost;

        public List<Seen> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = request.Headers.SelectMany(h => h.Value.Select(v => KeyValuePair.Create(h.Key, v))).ToList();
            lock (Requests)
                Requests.Add(new Seen(request.RequestUri!.Host, headers, body));

            if (request.RequestUri.Host == _failingHost)
            {
                var failure = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"error":{"message":"unavailable","type":"server_error"}}""", Encoding.UTF8, "application/json")
                };
                failure.Headers.TryAddWithoutValidation("Retry-After", "0");
                return failure;
            }

            const string reply = """{"id":"chatcmpl-test","object":"chat.completion","created":1700000000,"model":"example-model:7b","choices":[{"index":0,"message":{"role":"assistant","content":"{\"findings\":[]}"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }
    }

    private static bool Carries(Seen seen, string key) =>
        seen.Headers.Any(h => h.Value.Contains(key, StringComparison.Ordinal)) || seen.Body.Contains(key, StringComparison.Ordinal);

    private static void AssertNoKeyAndNoAuthorization(IEnumerable<Seen> requests)
    {
        foreach (var request in requests)
        {
            Assert.DoesNotContain(request.Headers, h => string.Equals(h.Key, "Authorization", StringComparison.OrdinalIgnoreCase));
            foreach (var key in new[] { OpenAiKey, AnthropicKey, CompatibleKey, AzureKey })
                Assert.False(Carries(request, key));
        }
    }

    [Fact]
    public void AnOllamaClient_WithEveryKeyVariableSet_SendsNoAuthorizationHeaderAndNoKey()
    {
        var router = new Router(null);
        var client = AiClientFactory.Create(new AiProviderConfig("ollama", "example-model:7b", TimeSpan.FromSeconds(30), AllowPrivateNetwork: true), router);

        client.Complete(new AiChatRequest("example-model:7b", "system text", "user text", 100, TimeSpan.FromSeconds(30)));

        var request = Assert.Single(router.Requests);
        Assert.Equal("localhost", request.Host);
        AssertNoKeyAndNoAuthorization(router.Requests);
    }

    [Fact]
    public void WhenAHostedProviderFailsAndOllamaServes_OllamaReceivesNoKey_AndTheHostedProviderOnlyItsOwn()
    {
        var router = new Router("api.openai.com");
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai",
            AllowPrivateNetwork = true,
            Fallback = [new AiFallbackEntry("ollama", "example-model:7b")]
        };
        var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff };
        IAiChatClient Build(AiProviderConfig c) => AiClientFactory.Create(c, router);
        var primary = Build(new AiProviderConfig("openai", "gpt-test", TimeSpan.FromSeconds(30)));

        new AICodeReviewPlugin(Build).Review(context, config, "gpt-test", [], primary);

        var record = Assert.IsType<AiCallRecord>(context.AiAudit.Call);
        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal("ollama", record.Provider);
        var toOpenAi = router.Requests.Where(r => r.Host == "api.openai.com").ToList();
        var toOllama = router.Requests.Where(r => r.Host == "localhost").ToList();
        Assert.NotEmpty(toOpenAi);
        Assert.Single(toOllama);
        Assert.All(toOpenAi, r => Assert.True(Carries(r, OpenAiKey)));
        AssertNoKeyAndNoAuthorization(toOllama);
    }

    [Fact]
    public void WhenOllamaFailsAndAHostedProviderServes_TheHostedProviderReceivesOnlyItsOwnKey()
    {
        var router = new Router("localhost");
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "ollama",
            Deployment = "example-model:7b",
            AllowPrivateNetwork = true,
            Fallback = [new AiFallbackEntry("openai", "gpt-test")]
        };
        var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff };
        IAiChatClient Build(AiProviderConfig c) => AiClientFactory.Create(c, router);
        var primary = Build(new AiProviderConfig("ollama", "example-model:7b", TimeSpan.FromSeconds(30), AllowPrivateNetwork: true));

        new AICodeReviewPlugin(Build).Review(context, config, "example-model:7b", [], primary);

        var toOllama = router.Requests.Where(r => r.Host == "localhost").ToList();
        var toOpenAi = router.Requests.Where(r => r.Host == "api.openai.com").ToList();
        Assert.NotEmpty(toOllama);
        Assert.Single(toOpenAi);
        AssertNoKeyAndNoAuthorization(toOllama);
        Assert.All(toOpenAi, r => Assert.True(Carries(r, OpenAiKey)));
        Assert.All(toOpenAi, r => Assert.False(Carries(r, AnthropicKey) || Carries(r, CompatibleKey) || Carries(r, AzureKey)));
    }
}
