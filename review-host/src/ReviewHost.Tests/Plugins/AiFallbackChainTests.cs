using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>
/// <c>ai.fallback</c> and <c>ai.maxCostPerRun</c>: when the chain moves on and when it stops, the shared deadline, the allow-lists for each entry, the cost cap before and between calls,
/// and the audit record. Scripted stub clients stand in for the providers, so no test makes a network call.
/// </summary>
public class AiFallbackChainTests
{
    private const string Diff = "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -0,0 +1,2 @@\n+var x = 1;\n+var y = 2;\n";
    private const string EmptyFindings = """{"findings": []}""";
    private const string OneFinding = """{"findings": [{"rule": "AI-Style", "severity": "Minor", "message": "m", "file": "src/a.cs", "line": 2, "suggestion": "s", "category": "Style", "confidence": 0.9}]}""";

    /// <summary>A client that answers each call with the next item of its script: an exception to throw or an <see cref="AiChatResponse"/> to return.</summary>
    private sealed class ScriptedClient : IAiChatClient
    {
        private readonly Queue<object> _script;
        private readonly TimeSpan _delay;

        public ScriptedClient(string provider, TimeSpan delay, params object[] script)
        {
            Provider = provider;
            _delay = delay;
            _script = new Queue<object>(script);
        }

        public ScriptedClient(string provider, params object[] script) : this(provider, TimeSpan.Zero, script)
        {
        }

        public string Provider { get; }

        public List<AiChatRequest> Requests { get; } = [];

        public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens) =>
            throw new NotSupportedException("The chain sends an AiChatRequest.");

        public AiChatResponse Complete(AiChatRequest request)
        {
            Requests.Add(request);
            if (_delay > TimeSpan.Zero)
                Thread.Sleep(_delay);
            var next = _script.Dequeue();
            if (next is Exception exception)
                throw exception;
            return (AiChatResponse)next;
        }
    }

    private static AiChatResponse Reply(string text = EmptyFindings, int input = 100, int output = 50, string? finish = null) =>
        new(text, new AiUsage(input, output), finish);

    private static Exception Http(int status) => new AiProviderException(status, 1);

    private static Exception TimedOut() => new AiTimeoutException(TimeSpan.FromSeconds(30), 1);

    private sealed class Chain
    {
        public Dictionary<string, ScriptedClient> Clients { get; } = [];
        public List<AiProviderConfig> Built { get; } = [];
        public Func<AiProviderConfig, IAiChatClient> Factory => config =>
        {
            Built.Add(config);
            if (!Clients.TryGetValue(config.Provider, out var client))
                throw new AiConfigurationException("no key");
            return client;
        };
    }

    private static ReviewContext Context() => new() { RepoRoot = ".", UnifiedDiff = Diff };

    private static AIConfig Config(params AiFallbackEntry[] fallback) => new()
    {
        Enabled = true,
        Provider = "openai",
        Fallback = fallback
    };

    private static (IReadOnlyList<Finding> Findings, AiCallRecord Record) Run(Chain chain, ScriptedClient primary, AIConfig config, string model = "gpt-4o")
    {
        var context = Context();
        var findings = new AICodeReviewPlugin(chain.Factory).Review(context, config, model, [], primary);
        return (findings, Assert.IsType<AiCallRecord>(context.AiAudit.Call));
    }

    private static void AssertChain(AiCallRecord record, params AiChainEntry[] expected) =>
        Assert.Equal(expected, record.Chain!.ToArray());

    private static void AssertOutcomes(AiCallRecord record, params string[] expected) =>
        Assert.Equal(expected, record.Chain!.Select(c => c.Outcome).ToArray());

    // A non-empty allow-list must name the host of every provider in the chain, the default hosts of openai and anthropic included.
    private static readonly string[] Hosts = ["api.openai.com", "api.anthropic.com", "models.acme-co.example"];

    private static readonly AiFallbackEntry Claude = new("anthropic", "claude-example-model");

    // ----- the triggers -----

    [Fact]
    public void ATimeout_MovesOnToTheNextEntry_AndTheAuditNamesThePathAndTheServingProvider()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", TimedOut());
        chain.Clients["anthropic"] = new ScriptedClient("anthropic", Reply(OneFinding));

        var (findings, record) = Run(chain, primary, Config(Claude));

        Assert.Single(findings);
        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal("anthropic", record.Provider);
        Assert.Equal("claude-example-model", record.Model);
        Assert.Equal(2, record.Attempts);
        AssertChain(record, new AiChainEntry("openai", "gpt-4o", "timeout"), new AiChainEntry("anthropic", "claude-example-model", "completed"));
    }

    [Fact]
    public void ABareTimeoutException_IsATimeoutToo()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", new TimeoutException());
        chain.Clients["anthropic"] = new ScriptedClient("anthropic", Reply());

        var (_, record) = Run(chain, primary, Config(Claude));

        Assert.Equal("timeout", record.Chain![0].Outcome);
        Assert.Equal(AiAuditStatus.Completed, record.Status);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(599)]
    public void Http429AndEvery5xx_MoveOnToTheNextEntry(int status)
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(status));
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (_, record) = Run(chain, primary, Config(Claude));

        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Single(second.Requests);
        Assert.Equal($"http-{status}", record.Chain![0].Outcome);
    }

    [Fact]
    public void AProviderError_MovesOnToTheNextEntry()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", new HttpRequestException("connection reset"));
        chain.Clients["anthropic"] = new ScriptedClient("anthropic", Reply());

        var (_, record) = Run(chain, primary, Config(Claude));

        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal("provider-error", record.Chain![0].Outcome);
    }

    // ----- the non-triggers -----

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(422)]
    [InlineData(301)]
    public void AnyOtherHttpStatus_EndsTheRun_AndTheNextEntryIsNeverBuiltOrCalled(int status)
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(status));
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (findings, record) = Run(chain, primary, Config(Claude));

        Assert.Empty(findings);
        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal($"http-{status}", record.Reason);
        Assert.Empty(second.Requests);
        Assert.Empty(chain.Built);
        AssertChain(record, new AiChainEntry("openai", "gpt-4o", $"http-{status}"));
    }

    private static Exception Failure(string kind) => kind switch
    {
        "http-request" => new HttpRequestException("connection reset"),
        "io" => new IOException("broken pipe"),
        "socket" => new System.Net.Sockets.SocketException(),
        "timeout" => new TimeoutException("timed out"),
        "wrapped" => new InvalidOperationException("wrapper", new HttpRequestException("connection reset")),
        "no-status" => new AiProviderException(0, 1),
        "null-reference" => new NullReferenceException(),
        "json" => new JsonException("bad json"),
        "invalid-operation" => new InvalidOperationException("a bug"),
        "argument" => new ArgumentException("a bug"),
        "format" => new FormatException("a bug"),
        "configuration" => new AiConfigurationException("no key"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [Theory]
    [InlineData("http-request")]
    [InlineData("io")]
    [InlineData("socket")]
    [InlineData("timeout")]
    [InlineData("wrapped")]
    [InlineData("no-status")]
    public void ANetworkFailureOrATimeout_MovesOnToTheNextEntry(string kind)
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Failure(kind));
        chain.Clients["anthropic"] = new ScriptedClient("anthropic", Reply());

        var (_, record) = Run(chain, primary, Config(Claude));

        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal(new[] { "anthropic" }, chain.Built.Select(b => b.Provider).ToArray());
    }

    [Theory]
    [InlineData("null-reference")]
    [InlineData("json")]
    [InlineData("invalid-operation")]
    [InlineData("argument")]
    [InlineData("format")]
    [InlineData("configuration")]
    public void AnyOtherException_RecordsProviderError_AndDoesNotMoveTheChain(string kind)
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Failure(kind));
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (findings, record) = Run(chain, primary, Config(Claude));

        Assert.Empty(findings);
        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal("provider-error", record.Reason);
        Assert.Empty(second.Requests);
        Assert.Empty(chain.Built);
        AssertChain(record, new AiChainEntry("openai", "gpt-4o", "provider-error"));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(599, true)]
    [InlineData(400, false)]
    [InlineData(408, false)]
    [InlineData(499, false)]
    public void IsFallbackTrigger_ForAnHttpStatus(int status, bool expected)
    {
        Assert.Equal(expected, AiGovernance.IsFallbackTrigger(new AiProviderException(status, 1)));
    }

    [Fact]
    public void AReplyThatIsNotJson_AfterTheRepair_DoesNotMoveOn()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Reply("not json"), Reply("still not json"));
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (_, record) = Run(chain, primary, Config(Claude));

        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal("reply-not-json", record.Reason);
        Assert.Equal(2, primary.Requests.Count);
        Assert.Empty(second.Requests);
        Assert.Empty(chain.Built);
    }

    [Fact]
    public void AReplyThatStopsAtTheOutputLimit_DoesNotMoveOn()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Reply("""{"findings": [{"rule": "AI-St""", finish: "length"));
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (_, record) = Run(chain, primary, Config(Claude));

        Assert.Equal("output-truncated", record.Reason);
        Assert.Empty(second.Requests);
        Assert.Empty(chain.Built);
    }

    [Fact]
    public void AFindingTheValidatorDrops_DoesNotMoveOn_AndTheRunCompletes()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Reply("""{"findings": [{"rule": "AI-Style", "severity": "Minor", "message": "m", "file": "src/not-in-the-diff.cs", "line": 1, "suggestion": "s", "category": "Style", "confidence": 0.9}]}"""));
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (findings, record) = Run(chain, primary, Config(Claude));

        Assert.Empty(findings);
        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal(1, record.Validation!.FileNotInDiff);
        Assert.Empty(second.Requests);
        AssertChain(record, new AiChainEntry("openai", "gpt-4o", "completed"));
    }

    [Fact]
    public void ASuccessfulPrimary_NeverBuildsAFallbackClient()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Reply());

        var (_, record) = Run(chain, primary, Config(Claude));

        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Empty(chain.Built);
        Assert.Equal(1, record.Attempts);
    }

    [Fact]
    public void ARepairCallThatFails_EndsTheRun_AndDoesNotMoveOn()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Reply("not json"), Http(503));
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (_, record) = Run(chain, primary, Config(Claude));

        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal("http-503", record.Reason);
        Assert.Empty(second.Requests);
    }

    // ----- the chain itself -----

    [Fact]
    public void EveryEntryFails_TheRunFailsWithTheReasonOfTheLastProvider_AndTheChainListsAll()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        chain.Clients["anthropic"] = new ScriptedClient("anthropic", Http(429));
        chain.Clients["openai-compatible"] = new ScriptedClient("openai-compatible", TimedOut());
        var config = Config(Claude, new AiFallbackEntry("openai-compatible", "acme-review-model", "https://models.acme-co.example/v1")) with { AllowedHosts = Hosts };

        var (findings, record) = Run(chain, primary, config);

        Assert.Empty(findings);
        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal("timeout", record.Reason);
        Assert.Equal("openai-compatible", record.Provider);
        AssertChain(record, new AiChainEntry("openai", "gpt-4o", "http-503"),
                new AiChainEntry("anthropic", "claude-example-model", "http-429"),
                new AiChainEntry("openai-compatible", "acme-review-model", "timeout"));
        Assert.Equal(3, record.Attempts);
    }

    [Fact]
    public void TheEntryIsBuiltWithItsOwnProviderModelAndBaseUrl_NeverTheOnesOfThePrimary()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        chain.Clients["openai-compatible"] = new ScriptedClient("openai-compatible", Reply());
        var config = Config(new AiFallbackEntry("openai-compatible", "acme-review-model", "https://models.acme-co.example/v1")) with
        {
            BaseUrl = null,
            AllowedHosts = Hosts
        };

        Run(chain, primary, config);

        var built = Assert.Single(chain.Built);
        Assert.Equal("openai-compatible", built.Provider);
        Assert.Equal("acme-review-model", built.Model);
        Assert.Equal("https://models.acme-co.example/v1", built.BaseUrl);
        Assert.Null(built.ApiKey);
        Assert.Null(built.Endpoint);
    }

    [Fact]
    public void TheRequestOfAnEntryCarriesItsOwnModel_AndTheSamePrompts()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        Run(chain, primary, Config(Claude));

        var first = Assert.Single(primary.Requests);
        var fallback = Assert.Single(second.Requests);
        Assert.Equal("gpt-4o", first.Model);
        Assert.Equal("claude-example-model", fallback.Model);
        Assert.Equal(first.SystemPrompt, fallback.SystemPrompt);
        Assert.Equal(first.UserMessage, fallback.UserMessage);
        Assert.Equal(first.MaxOutputTokens, fallback.MaxOutputTokens);
    }

    [Fact]
    public void WithoutFallback_TheAuditHasNoChain_AndThePrimaryGetsTheWholeDeadline()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Reply());

        var (_, record) = Run(chain, primary, Config() with { TimeoutSeconds = 45 });

        Assert.Null(record.Chain);
        Assert.Equal(TimeSpan.FromSeconds(45), Assert.Single(primary.Requests).Timeout);
    }

    // ----- allow-lists apply to each entry -----

    [Fact]
    public void AnEntryOutsideAllowedProviders_IsNeverBuilt_AndTheChainSaysWhy()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        var config = Config(Claude) with { AllowedProviders = ["openai"] };

        var (_, record) = Run(chain, primary, config);

        Assert.Empty(chain.Built);
        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal("http-503", record.Reason);
        AssertChain(record, new AiChainEntry("openai", "gpt-4o", "http-503"), new AiChainEntry("anthropic", "claude-example-model", "provider-not-allowed"));
    }

    [Fact]
    public void AnEntryOutsideAllowedModels_IsNeverBuilt_AndTheChainSaysWhy()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        var config = Config(Claude) with { AllowedModels = ["gpt-4o*"] };

        var (_, record) = Run(chain, primary, config);

        Assert.Empty(chain.Built);
        Assert.Equal("model-not-allowed", record.Chain![1].Outcome);
    }

    [Fact]
    public void AnEntryWithAHostOutsideAllowedHosts_IsNeverBuilt_AndTheChainSaysWhy()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        var config = Config(new AiFallbackEntry("openai-compatible", "acme-review-model", "https://other.acme-co.example/v1")) with
        {
            AllowedHosts = ["api.openai.com"]
        };

        var (_, record) = Run(chain, primary, config);

        Assert.Empty(chain.Built);
        Assert.Equal("host-not-allowed", record.Chain![1].Outcome);
    }

    [Fact]
    public void ARefusedEntry_IsSkipped_AndTheNextListedEntryServes()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        chain.Clients["openai-compatible"] = new ScriptedClient("openai-compatible", Reply());
        var config = Config(Claude, new AiFallbackEntry("openai-compatible", "acme-review-model", "https://models.acme-co.example/v1")) with
        {
            AllowedProviders = ["openai", "openai-compatible"],
            AllowedHosts = Hosts
        };

        var (_, record) = Run(chain, primary, config);

        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal(new[] { "openai-compatible" }, chain.Built.Select(b => b.Provider).ToArray());
        AssertOutcomes(record, "http-503", "provider-not-allowed", "completed");
    }

    [Fact]
    public void AnEntryThatCannotBeSetUp_IsSkipped_AndTheNextEntryServes()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        chain.Clients["openai-compatible"] = new ScriptedClient("openai-compatible", Reply());
        var config = Config(Claude, new AiFallbackEntry("openai-compatible", "acme-review-model", "https://models.acme-co.example/v1")) with
        {
            AllowedHosts = Hosts
        };

        // No client is registered for "anthropic", so the factory throws as it does for a missing key.
        var (_, record) = Run(chain, primary, config);

        Assert.Equal(AiAuditStatus.Completed, record.Status);
        AssertOutcomes(record, "http-503", "not-configured", "completed");
    }

    [Fact]
    public void ARefusedPrimary_MakesNoCall_AndNoEntryIsTried()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Reply());
        chain.Clients["anthropic"] = new ScriptedClient("anthropic", Reply());
        var config = Config(Claude) with { AllowedProviders = ["anthropic"] };

        var (_, record) = Run(chain, primary, config);

        Assert.Empty(primary.Requests);
        Assert.Empty(chain.Built);
        Assert.Equal("provider-not-allowed", record.Reason);
        Assert.Equal(AiAuditStatus.Skipped, record.Status);
    }

    // ----- the single deadline -----

    [Fact]
    public void ThePrimaryKeepsAReserveForEachLaterEntry_NotAnEqualShare_AndTheDeadlineIsNeverExtended()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        var second = new ScriptedClient("anthropic", Http(503));
        var third = new ScriptedClient("openai-compatible", Reply());
        chain.Clients["anthropic"] = second;
        chain.Clients["openai-compatible"] = third;
        var config = Config(Claude, new AiFallbackEntry("openai-compatible", "acme-review-model", "https://models.acme-co.example/v1")) with
        {
            TimeoutSeconds = 60,
            AllowedHosts = Hosts
        };

        Run(chain, primary, config);

        var sixty = TimeSpan.FromSeconds(60);
        // 60 seconds less 10 seconds of reserve for each of the two later entries.
        Assert.Equal(TimeSpan.FromSeconds(40), Assert.Single(primary.Requests).Timeout);
        var secondTimeout = Assert.Single(second.Requests).Timeout;
        Assert.InRange(secondTimeout, TimeSpan.FromSeconds(49), TimeSpan.FromSeconds(50));
        var thirdTimeout = Assert.Single(third.Requests).Timeout;
        Assert.InRange(thirdTimeout, TimeSpan.FromSeconds(58), sixty);
        // What the clients were built with never exceeds the deadline either.
        Assert.All(chain.Built, b => Assert.True(b.Timeout <= sixty && b.Timeout > TimeSpan.Zero));
    }

    [Theory]
    [InlineData(60, 60, 0, 60)]
    [InlineData(60, 60, 1, 50)]
    [InlineData(60, 60, 3, 30)]
    [InlineData(20, 20, 2, 12)]
    [InlineData(5, 5, 3, 2)]
    [InlineData(60, 36, 2, 16)]
    public void CallShare_HoldsBackTheSmallerOfTenSecondsAndAFifthOfTheTimeoutForEachLaterEntry(int timeoutSeconds, int leftSeconds, int later, int expectedSeconds)
    {
        var share = AICodeReviewPlugin.CallShare(TimeSpan.FromSeconds(timeoutSeconds), TimeSpan.FromSeconds(leftSeconds), later);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), share);
    }

    [Fact]
    public void CallShare_WhenTheReservesLeaveLessThanAnEqualShare_GivesTheEqualShare()
    {
        // 21 s left, two later entries: the reserves (2 x 10 s) would leave 1 s; an equal split gives 7 s.
        var share = AICodeReviewPlugin.CallShare(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(21), 2);

        Assert.Equal(TimeSpan.FromSeconds(7), share);
    }

    [Fact]
    public void CallShare_WhenTheReservesWouldUseUpTheTime_DividesItEqually()
    {
        var share = AICodeReviewPlugin.CallShare(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(12), 2);

        Assert.Equal(TimeSpan.FromSeconds(4), share);
    }

    [Fact]
    public void AnEntryThatTheListsRefuse_HoldsNoReserve()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Reply());

        Run(chain, primary, Config(Claude) with { TimeoutSeconds = 60, AllowedProviders = ["openai"] });

        Assert.Equal(TimeSpan.FromSeconds(60), Assert.Single(primary.Requests).Timeout);
    }

    [Fact]
    public void AnEntryThatIsNotConfigured_HoldsNoReserve_ButAConfiguredOneDoes()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Reply());
        var config = Config(Claude, new AiFallbackEntry("openai-compatible", "acme-review-model", "https://models.acme-co.example/v1")) with
        {
            TimeoutSeconds = 60,
            AllowedHosts = Hosts
        };
        var plugin = new AICodeReviewPlugin(chain.Factory, (_, entry) => entry.Provider != "anthropic");

        plugin.Review(Context(), config, "gpt-4o", [], primary);

        // Only the openai-compatible entry can run, so one reserve of 10 seconds is held back.
        Assert.Equal(TimeSpan.FromSeconds(50), Assert.Single(primary.Requests).Timeout);
        Assert.Empty(chain.Built);
    }

    [Fact]
    public void TheRealProbe_JudgesAnEntryByItsOwnKey()
    {
        var config = Config(Claude);

        Assert.False(AiClientFactory.IsConfigured(config, Claude, _ => null));
        Assert.False(AiClientFactory.IsConfigured(config, Claude, name => name == "OPENAI_API_KEY" ? "test-value" : null));
        Assert.True(AiClientFactory.IsConfigured(config, Claude, name => name == "ANTHROPIC_API_KEY" ? "test-value" : null));
    }

    [Fact]
    public void WhenTheDeadlineHasPassed_NoEntryIsBuiltOrCalled_AndTheChainSaysDeadline()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", TimeSpan.FromMilliseconds(1200), Http(503));
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (_, record) = Run(chain, primary, Config(Claude) with { TimeoutSeconds = 1 });

        Assert.Empty(second.Requests);
        Assert.Empty(chain.Built);
        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal("http-503", record.Reason);
        AssertOutcomes(record, "http-503", "deadline");
    }

    [Fact]
    public void TheRepairCallGetsOnlyTheTimeThatIsLeft_AfterAnEntryHasServed()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        var second = new ScriptedClient("anthropic", Reply("not json"), Reply());
        chain.Clients["anthropic"] = second;

        var (_, record) = Run(chain, primary, Config(Claude) with { TimeoutSeconds = 60 });

        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal(2, second.Requests.Count);
        Assert.True(second.Requests[1].Timeout <= second.Requests[0].Timeout);
        Assert.Equal(3, record.Attempts);
    }

    // ----- the cost cap -----

    // Rates and token limit chosen so that one call is estimated at about 1.3 whatever the prompt length (the output part is 1.0).
    private static AIConfig Priced(decimal cap, params AiFallbackEntry[] fallback) => Config(fallback) with
    {
        MaxTokens = 1000,
        CostPerMillionInputTokens = 1000m,
        CostPerMillionOutputTokens = 1000m,
        MaxCostPerRun = cap
    };

    [Fact]
    public void ACapBelowTheEstimate_MakesNoCall_AndAuditsSkippedWithCostCap()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Reply());

        var (findings, record) = Run(chain, primary, Priced(0.5m));

        Assert.Empty(findings);
        Assert.Empty(primary.Requests);
        Assert.Equal(AiAuditStatus.Skipped, record.Status);
        Assert.Equal("cost-cap", record.Reason);
        Assert.Equal("openai", record.Provider);
        Assert.Null(record.Attempts);
    }

    [Fact]
    public void ACapOfZero_MakesNoCall()
    {
        var primary = new ScriptedClient("openai", Reply());

        var (_, record) = Run(new Chain(), primary, Priced(0m));

        Assert.Empty(primary.Requests);
        Assert.Equal("cost-cap", record.Reason);
    }

    [Fact]
    public void ACapAboveTheEstimate_Calls()
    {
        var primary = new ScriptedClient("openai", Reply());

        var (_, record) = Run(new Chain(), primary, Priced(5m));

        Assert.Single(primary.Requests);
        Assert.Equal(AiAuditStatus.Completed, record.Status);
    }

    [Fact]
    public void ACapWithoutBothRates_MakesNoCall_AndAuditsTheReason()
    {
        var primary = new ScriptedClient("openai", Reply());
        var config = Config() with { MaxCostPerRun = 5m, CostPerMillionInputTokens = 1000m };

        var (_, record) = Run(new Chain(), primary, config);

        Assert.Empty(primary.Requests);
        Assert.Equal(AiAuditStatus.Skipped, record.Status);
        Assert.Equal("cost-rates-missing", record.Reason);
    }

    [Fact]
    public void NoCap_NeedsNoRates_AndLimitsNothing()
    {
        var primary = new ScriptedClient("openai", Reply());

        var (_, record) = Run(new Chain(), primary, Config() with { MaxTokens = 1_000_000 });

        Assert.Equal(AiAuditStatus.Completed, record.Status);
    }

    [Fact]
    public void ATimeoutCountsAtItsEstimate_SoACapThatCannotPayForASecondCallStopsTheChain()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", TimedOut());
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (_, record) = Run(chain, primary, Priced(1.8m, Claude));

        Assert.Single(primary.Requests);
        Assert.Empty(second.Requests);
        Assert.Empty(chain.Built);
        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal("cost-cap", record.Reason);
        AssertOutcomes(record, "timeout", "cost-cap");
    }

    [Fact]
    public void ACapThatPaysForTwoCalls_LetsTheChainMoveOn()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", TimedOut());
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (_, record) = Run(chain, primary, Priced(3.2m, Claude));

        Assert.Single(second.Requests);
        Assert.Equal(AiAuditStatus.Completed, record.Status);
    }

    [Fact]
    public void AnHttpErrorCountsNothing_SoACapThatPaysForOneCallStillLetsTheChainMoveOn()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        var second = new ScriptedClient("anthropic", Reply());
        chain.Clients["anthropic"] = second;

        var (_, record) = Run(chain, primary, Priced(1.8m, Claude));

        Assert.Single(second.Requests);
        Assert.Equal(AiAuditStatus.Completed, record.Status);
    }

    [Fact]
    public void TheReportedUsageIsAddedToTheSpend_SoTheRepairCallIsNotMadeOverTheCap()
    {
        var chain = new Chain();
        // The first reply reports 1000 input and 1000 output tokens: 2.0 at these rates. The repair call is estimated at about 1.3 more, which is over the cap of 2.5.
        var primary = new ScriptedClient("openai", Reply("not json", input: 1000, output: 1000), Reply());

        var (_, record) = Run(chain, primary, Priced(2.5m));

        Assert.Single(primary.Requests);
        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal("cost-cap", record.Reason);
        Assert.Equal(1, record.Attempts);
        Assert.Equal(1000, record.Usage!.InputTokens);
    }

    [Fact]
    public void ACheapFirstReply_LeavesRoomForTheRepairCall()
    {
        var primary = new ScriptedClient("openai", Reply("not json", input: 10, output: 10), Reply());

        var (_, record) = Run(new Chain(), primary, Priced(2.9m));

        Assert.Equal(2, primary.Requests.Count);
        Assert.Equal(AiAuditStatus.Completed, record.Status);
    }

    [Fact]
    public void AMissingUsageCountsAtItsEstimate_SoItNeverLowersTheSpend()
    {
        var primary = new ScriptedClient("openai", new AiChatResponse("not json", new AiUsage(null, null)), Reply());

        var (_, record) = Run(new Chain(), primary, Priced(2.2m));

        // The output part is estimated at ai.maxTokens (1.0) and the input part from the prompt, so the repair call (another 1.3 or so) would pass 2.2.
        Assert.Single(primary.Requests);
        Assert.Equal("cost-cap", record.Reason);
    }

    [Fact]
    public void TheAuditCostIsTheUsageOfTheServingCallAtThePolicyRates()
    {
        var primary = new ScriptedClient("openai", Reply(input: 2000, output: 500));
        var config = Priced(5m);

        var context = Context();
        new AICodeReviewPlugin(_ => primary).Review(context, config, "gpt-4o", [], primary);
        var audit = AiAuditBuilder.Build(config, context.AiAudit.Call, 0, 0);

        Assert.Equal(2.5m, audit.EstimatedCost);
    }

    // ----- the audit -----

    [Fact]
    public void TheBuilderCarriesTheChain_AndItSerialisesWithoutAnyEndpointOrKey()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(503));
        chain.Clients["anthropic"] = new ScriptedClient("anthropic", Reply());
        var config = Config(new AiFallbackEntry("anthropic", "claude-example-model", "https://claude.acme-co.example/anthropic")) with { AllowedHosts = ["api.openai.com", "claude.acme-co.example"] };

        var context = Context();
        new AICodeReviewPlugin(chain.Factory).Review(context, config, "gpt-4o", [], primary);
        var audit = AiAuditBuilder.Build(config, context.AiAudit.Call, 0, 0);

        Assert.Equal(2, audit.Chain!.Count);
        var json = JsonSerializer.Serialize(audit);
        using var doc = JsonDocument.Parse(json);
        var entries = doc.RootElement.GetProperty("Chain").EnumerateArray().ToList();
        Assert.Equal("openai", entries[0].GetProperty("Provider").GetString());
        Assert.Equal("http-503", entries[0].GetProperty("Outcome").GetString());
        Assert.Equal("completed", entries[1].GetProperty("Outcome").GetString());
        Assert.DoesNotContain("claude.acme-co.example", json);
        Assert.DoesNotContain("https://", json);
    }

    [Fact]
    public void ARunThatEndsWithoutACall_HasNoChain()
    {
        var audit = AiAuditBuilder.Build(Config(Claude), null, 0, 0);

        Assert.Null(audit.Chain);
        Assert.Equal(AiAuditStatus.Skipped, audit.Status);
    }

    [Fact]
    public void AChainRunNeverGates_AnAiFindingFromTheServingProviderIsAdvisory()
    {
        var chain = new Chain();
        var primary = new ScriptedClient("openai", Http(429));
        chain.Clients["anthropic"] = new ScriptedClient("anthropic", Reply(OneFinding));

        var (findings, _) = Run(chain, primary, Config(Claude));

        var finding = Assert.Single(findings) with { SourcePlugin = "AICodeReview", Severity = Severity.Blocker };
        var gate = new GateConfig { FailThreshold = Severity.Info, AdvisoryOnly = false };
        Assert.True(GateLogic.Passes([finding], gate));
    }
}
