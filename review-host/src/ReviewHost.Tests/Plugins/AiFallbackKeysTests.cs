using System.Net;
using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>Tests that set process environment variables for the chain run in one collection that never runs in parallel with another test.</summary>
[CollectionDefinition("AiChainEnvironment", DisableParallelization = true)]
public sealed class AiChainEnvironmentCollection
{
}

/// <summary>
/// Each provider of a fallback chain reads only its own key variable. The real client factory runs behind an in-process handler, with a different synthetic key in every
/// key variable, and the tests check on the wire which key each host receives. The variables are restored when a test ends.
/// </summary>
[Collection("AiChainEnvironment")]
public sealed class AiFallbackKeysTests : IDisposable
{
    private const string OpenAiKey = "synthetic-openai-key-0001";
    private const string AnthropicKey = "synthetic-anthropic-key-0002";
    private const string CompatibleKey = "synthetic-compatible-key-0003";
    private const string AzureKey = "synthetic-azure-key-0004";

    private const string Diff = "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -0,0 +1,2 @@\n+var x = 1;\n+var y = 2;\n";

    private static readonly string[] Names = ["OPENAI_API_KEY", "ANTHROPIC_API_KEY", "EIP_AI_API_KEY", "AZURE_AI_KEY", "AZURE_AI_ENDPOINT", "AZURE_AI_DEPLOYMENT"];
    private readonly Dictionary<string, string?> _saved = Names.ToDictionary(n => n, Environment.GetEnvironmentVariable);

    public AiFallbackKeysTests()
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

    private sealed record Seen(string Host, List<string> HeaderValues);

    /// <summary>Answers every request to the failing host with HTTP 503 (no waiting between the SDK's retries) and every other request with a valid reply, and records the headers.</summary>
    private sealed class Router : HttpMessageHandler
    {
        private readonly string _failingHost;

        public Router(string failingHost) => _failingHost = failingHost;

        public List<Seen> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var values = request.Headers.SelectMany(h => h.Value).ToList();
            lock (Requests)
                Requests.Add(new Seen(request.RequestUri!.Host, values));

            if (request.RequestUri.Host == _failingHost)
            {
                var failure = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"error":{"message":"unavailable","type":"server_error"}}""", Encoding.UTF8, "application/json")
                };
                failure.Headers.TryAddWithoutValidation("Retry-After", "0");
                return Task.FromResult(failure);
            }

            const string anthropicBody = """{"id":"msg_01FixtureSynthetic","type":"message","role":"assistant","model":"claude-test","content":[{"type":"text","text":"{\"findings\":[]}"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}""";
            const string openAiBody = """{"id":"chatcmpl-test","object":"chat.completion","created":1700000000,"model":"gpt-test","choices":[{"index":0,"message":{"role":"assistant","content":"{\"findings\":[]}"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""";
            var body = request.RequestUri.Host == "api.anthropic.com" ? anthropicBody : openAiBody;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static bool Carries(Seen seen, string key) => seen.HeaderValues.Any(v => v.Contains(key, StringComparison.Ordinal));

    private static void AssertNoOtherKey(IEnumerable<Seen> seen, params string[] allowed)
    {
        foreach (var key in new[] { OpenAiKey, AnthropicKey, CompatibleKey, AzureKey }.Except(allowed))
            Assert.DoesNotContain(seen, s => Carries(s, key));
    }

    private static AiCallRecord Review(Router router, AIConfig config, string primaryProvider, string primaryModel)
    {
        var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff };
        IAiChatClient Build(AiProviderConfig c) => AiClientFactory.Create(c, router);
        var primary = Build(new AiProviderConfig(primaryProvider, primaryModel, TimeSpan.FromSeconds(30)));

        new AICodeReviewPlugin(Build).Review(context, config, primaryModel, [], primary);

        return Assert.IsType<AiCallRecord>(context.AiAudit.Call);
    }

    [Fact]
    public void WhenOpenAiFailsAndAnthropicServes_EachHostReceivesOnlyItsOwnKey()
    {
        var router = new Router("api.openai.com");
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai",
            Fallback = [new AiFallbackEntry("anthropic", "claude-test")]
        };

        var record = Review(router, config, "openai", "gpt-test");

        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal("anthropic", record.Provider);
        Assert.Equal(new[] { "http-503", "completed" }, record.Chain!.Select(c => c.Outcome).ToArray());

        var toOpenAi = router.Requests.Where(r => r.Host == "api.openai.com").ToList();
        var toAnthropic = router.Requests.Where(r => r.Host == "api.anthropic.com").ToList();
        Assert.NotEmpty(toOpenAi);
        Assert.Single(toAnthropic);
        Assert.All(toOpenAi, r => Assert.True(Carries(r, OpenAiKey)));
        Assert.All(toAnthropic, r => Assert.True(Carries(r, AnthropicKey)));
        AssertNoOtherKey(toOpenAi, OpenAiKey);
        AssertNoOtherKey(toAnthropic, AnthropicKey);
        Assert.Equal(2, router.Requests.Select(r => r.Host).Distinct().Count());
    }

    [Fact]
    public void WhenAnthropicFailsAndOpenAiServes_EachHostReceivesOnlyItsOwnKey()
    {
        var router = new Router("api.anthropic.com");
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "anthropic",
            Deployment = "claude-test",
            Fallback = [new AiFallbackEntry("openai", "gpt-test")]
        };

        var record = Review(router, config, "anthropic", "claude-test");

        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal("openai", record.Provider);

        var toAnthropic = router.Requests.Where(r => r.Host == "api.anthropic.com").ToList();
        var toOpenAi = router.Requests.Where(r => r.Host == "api.openai.com").ToList();
        Assert.NotEmpty(toAnthropic);
        Assert.Single(toOpenAi);
        Assert.All(toAnthropic, r => Assert.True(Carries(r, AnthropicKey)));
        Assert.All(toOpenAi, r => Assert.True(Carries(r, OpenAiKey)));
        AssertNoOtherKey(toAnthropic, AnthropicKey);
        AssertNoOtherKey(toOpenAi, OpenAiKey);
    }

    [Fact]
    public void AnEntryWhoseKeyVariableIsNotSet_IsNotConfigured_AndNeverReceivesAnotherProvidersKey()
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);
        var router = new Router("api.openai.com");
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai",
            Fallback = [new AiFallbackEntry("anthropic", "claude-test")]
        };

        var record = Review(router, config, "openai", "gpt-test");

        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal("http-503", record.Reason);
        Assert.Equal(new[] { "http-503", "not-configured" }, record.Chain!.Select(c => c.Outcome).ToArray());
        Assert.DoesNotContain(router.Requests, r => r.Host == "api.anthropic.com");
        AssertNoOtherKey(router.Requests, OpenAiKey);
    }
}
