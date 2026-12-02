using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.AiEval;

/// <summary>
/// The redaction canary test. For every provider the factory builds, the real client (the real SDK, with a fake network handler) is driven through the real
/// plugin on every redaction case. The reply to the first request is not JSON, so the plugin sends its one repair request too. The test reads each
/// HTTP request that left the client (URL, headers and body) and fails when any seeded canary value is in it.
/// </summary>
public class AiEvalCanaryTests
{
    private static readonly string[] Providers = { "azure-openai", "openai", "openai-compatible", "anthropic", "ollama" };

    private static AiProviderConfig ConfigFor(string provider) => provider switch
    {
        "azure-openai" => new AiProviderConfig("azure-openai", "gpt-test", TimeSpan.FromSeconds(30), null, false, "https://acme-eip-ai.openai.azure.com/", "test-key"),
        "openai" => new AiProviderConfig("openai", "gpt-test", TimeSpan.FromSeconds(30), null, false, null, "test-key"),
        "openai-compatible" => new AiProviderConfig("openai-compatible", "gpt-test", TimeSpan.FromSeconds(30), "https://gateway.acme-co.example/v1", false, null, "test-key", new[] { "gateway.acme-co.example" }),
        "anthropic" => new AiProviderConfig("anthropic", "claude-test", TimeSpan.FromSeconds(30), null, false, null, "test-key"),
        "ollama" => new AiProviderConfig("ollama", "llama-test", TimeSpan.FromSeconds(30), null, true, null, null),
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    /// <summary>Answers every request with a valid reply of the provider's own shape and keeps what it was sent.</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly bool _anthropic;
        private int _count;

        public CapturingHandler(bool anthropic) => _anthropic = anthropic;

        public List<string> Sent { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = string.Join("\n", request.Headers.SelectMany(h => h.Value));
            Sent.Add(request.RequestUri + "\n" + headers + "\n" + body);

            // The first reply is not JSON, so the plugin sends its repair request; the second is an empty list of findings.
            var text = _count++ == 0 ? "I could not format my answer." : "{\"findings\":[]}";
            var json = _anthropic
                ? JsonSerializer.Serialize(new
                {
                    id = "msg_01FixtureSynthetic",
                    type = "message",
                    role = "assistant",
                    model = "claude-test",
                    content = new[] { new { type = "text", text } },
                    stop_reason = "end_turn",
                    stop_sequence = (string?)null,
                    usage = new { input_tokens = 10, output_tokens = 5 }
                })
                : JsonSerializer.Serialize(new
                {
                    id = "chatcmpl-test",
                    @object = "chat.completion",
                    created = 1700000000,
                    model = "gpt-test",
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
                });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>The text with each JSON unicode escape replaced by its character, so a value that a JSON writer escaped is still found.</summary>
    private static string DecodeUnicodeEscapes(string text) =>
        Regex.Replace(text, @"\\u([0-9a-fA-F]{4})", match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString(), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    [Fact]
    public void EveryProviderTheFactoryBuilds_IsCoveredByTheCanaryTest()
    {
        Assert.Equal(AiClientFactory.SupportedProviders.OrderBy(p => p, StringComparer.Ordinal).ToList(), Providers.OrderBy(p => p, StringComparer.Ordinal).ToList());
    }

    [Theory]
    [InlineData("azure-openai")]
    [InlineData("openai")]
    [InlineData("openai-compatible")]
    [InlineData("anthropic")]
    [InlineData("ollama")]
    public void NoRequestOfTheProvider_CarriesACanary(string provider)
    {
        var config = ConfigFor(provider);
        var cases = EvalDataset.Load(EvalPaths.Root()).Where(c => c.UsedCanaries.Count > 0).ToList();
        Assert.True(cases.Count >= 3, "The dataset needs its redaction cases.");

        foreach (var evalCase in cases)
        {
            var handler = new CapturingHandler(provider == "anthropic");
            var client = AiClientFactory.Create(config, handler);

            var run = EvalRunner.Run(evalCase, client, config.Model, new AIConfig { Enabled = true, Provider = provider, Deployment = config.Model, TimeoutSeconds = 30 });

            Assert.NotNull(run.Audit);
            Assert.Equal(AiAuditStatus.Completed, run.Audit!.Status);
            Assert.Equal(provider, run.Audit.Provider);
            Assert.Equal(2, run.Requests.Count);
            Assert.True(handler.Sent.Count >= run.Requests.Count, $"{provider}: the client sent fewer requests than the plugin made.");

            // The test is not vacuous: redaction replaced something, and the request still carries the pull request.
            var redactions = run.Audit.Redactions;
            Assert.True(redactions.Diff + redactions.PrTitle + redactions.PrBody + redactions.WorkItems > 0, $"{provider}/{evalCase.Id}: nothing was redacted.");
            var changedFile = Path.GetFileName(evalCase.BuildContext().ChangedFiles[0]);
            foreach (var sent in handler.Sent)
            {
                Assert.Contains("[REDACTED:", sent);
                Assert.Contains(changedFile, sent);
                var decoded = DecodeUnicodeEscapes(sent);
                foreach (var (name, value) in EvalCanaries.Values)
                {
                    Assert.False(sent.Contains(value, StringComparison.Ordinal), $"{provider}/{evalCase.Id}: the request carries the canary '{name}'.");
                    Assert.False(decoded.Contains(value, StringComparison.Ordinal), $"{provider}/{evalCase.Id}: the request carries the canary '{name}' in escaped form.");
                }
            }
        }
    }
}
