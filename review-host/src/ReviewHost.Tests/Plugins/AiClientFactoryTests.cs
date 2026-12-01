using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>
/// The client factory and the Microsoft.Extensions.AI adapter. A stub <see cref="IChatClient"/> stands in for the model, so no test makes a
/// network call. Every test that reads or sets an environment variable lives in this class, so they run one after another.
/// </summary>
public class AiClientFactoryTests
{
    private const string FindingsReply = """
        {"findings": [
          {"rule": "AI-Security", "severity": "Major", "message": "m1", "file": "src/a.cs", "line": 3, "suggestion": "s", "category": "Security", "confidence": 0.9}
        ]}
        """;

    private sealed class StubChatClient : IChatClient
    {
        private readonly Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>> _handler;

        public StubChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>> handler)
        {
            _handler = handler;
        }

        public IReadOnlyList<ChatMessage> LastMessages { get; private set; } = [];
        public ChatOptions? LastOptions { get; private set; }
        public int Calls { get; private set; }

        public static StubChatClient Replying(string text, UsageDetails? usage = null) =>
            new((_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { Usage = usage }));

        /// <summary>A client that honours the cancellation token, as a real SDK does.</summary>
        public static StubChatClient Hanging() =>
            new(async (_, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return new ChatResponse();
            });

        /// <summary>A client that never completes and ignores the token.</summary>
        public static StubChatClient Deaf() =>
            new((_, _, _) => new TaskCompletionSource<ChatResponse>().Task);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastMessages = messages.ToList();
            LastOptions = options;
            return _handler(LastMessages, options, cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static AiProviderConfig Config(string provider = "azure-openai", string? baseUrl = null, bool allowPrivateNetwork = false, string? endpoint = "https://acme-eip-ai.openai.azure.com/", string? apiKey = "test-key") =>
        new(provider, "gpt-test", TimeSpan.FromSeconds(30), baseUrl, allowPrivateNetwork, endpoint, apiKey);

    private static ReviewContext Context(string? policyPath = null) => new()
    {
        RepoRoot = ".",
        UnifiedDiff = "+++ b/src/a.cs\n+var x = 1;\n",
        PolicyPath = policyPath
    };

    // ----- Factory: one test per provider value -----

    [Theory]
    [InlineData("azure-openai")]
    [InlineData("Azure-OpenAI")]
    [InlineData("  azure-openai  ")]
    [InlineData("")]
    public void Create_AzureOpenAi_ReturnsAClientLabelledAzureOpenAi(string provider)
    {
        var client = AiClientFactory.Create(Config(provider));

        Assert.Equal("azure-openai", client.Provider);
        Assert.IsType<MeaiAiChatClient>(client);
    }

    [Theory]
    [InlineData("mistral")]
    [InlineData("bedrock")]
    public void Create_AnUnsupportedProvider_ThrowsAConfigurationException_WithoutEchoingTheValue(string provider)
    {
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(provider)));

        Assert.DoesNotContain(provider, ex.Message);
        Assert.Contains("azure-openai", ex.Message);
    }

    [Fact]
    public void Create_WithoutCredentials_ThrowsAConfigurationException_ThatNamesNoValue()
    {
        var noKey = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(apiKey: "")));
        var noEndpoint = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(endpoint: " ")));

        Assert.Contains("AZURE_AI_KEY", noKey.Message);
        Assert.Contains("AZURE_AI_ENDPOINT", noEndpoint.Message);
    }

    [Fact]
    public void Create_ABaseUrlThatTheGuardRefuses_ThrowsAConfigurationException()
    {
        var http = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl: "http://gateway.acme-co.example/azure")));
        var metadata = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl: "https://169.254.169.254/latest", allowPrivateNetwork: true)));
        var loopback = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl: "https://127.0.0.1:8443/v1")));

        Assert.Contains(AiEndpointGuard.NotHttps, http.Message);
        Assert.Contains(AiEndpointGuard.LinkLocal, metadata.Message);
        Assert.Contains(AiEndpointGuard.PrivateAddress, loopback.Message);
    }

    [Fact]
    public void Create_ABaseUrlOnAPrivateNetwork_IsAcceptedWhenAllowed()
    {
        var client = AiClientFactory.Create(Config(baseUrl: "https://10.0.0.5:8443/azure", allowPrivateNetwork: true));

        Assert.Equal("azure-openai", client.Provider);
    }

    [Fact]
    public void ProviderConfig_ToString_NeverShowsTheKeyOrTheEndpoint()
    {
        var text = Config(apiKey: "super-secret-key").ToString();

        Assert.DoesNotContain("super-secret-key", text);
        Assert.DoesNotContain("openai.azure.com", text);
        Assert.Contains("azure-openai", text);
    }

    [Fact]
    public void SupportedProviders_ListsAzureOpenAi_AndNormaliseGivesTheDefault()
    {
        Assert.Contains("azure-openai", AiClientFactory.SupportedProviders);
        Assert.Equal("azure-openai", AiClientFactory.NormaliseProvider(null));
        Assert.Equal("azure-openai", AiClientFactory.NormaliseProvider("  "));
        Assert.Equal("mistral", AiClientFactory.NormaliseProvider(" Mistral "));
        Assert.True(AiClientFactory.IsSupportedProvider("AZURE-OPENAI"));
        Assert.False(AiClientFactory.IsSupportedProvider("mistral"));
    }

    // ----- Azure base URL -----

    [Theory]
    [InlineData("https://acme-eip-ai.openai.azure.com/", "https://acme-eip-ai.openai.azure.com/openai/v1/")]
    [InlineData("https://acme-eip-ai.openai.azure.com", "https://acme-eip-ai.openai.azure.com/openai/v1/")]
    [InlineData("https://acme-eip-ai.openai.azure.com/openai", "https://acme-eip-ai.openai.azure.com/openai/v1/")]
    [InlineData("https://acme-eip-ai.openai.azure.com/openai/v1", "https://acme-eip-ai.openai.azure.com/openai/v1/")]
    [InlineData("https://acme-eip-ai.openai.azure.com/openai/v1/", "https://acme-eip-ai.openai.azure.com/openai/v1/")]
    [InlineData("https://acme-eip-ai.openai.azure.com/?api-version=2024-10-21", "https://acme-eip-ai.openai.azure.com/openai/v1/")]
    [InlineData("https://acme-eip-ai.services.ai.azure.com/api/projects/acme", "https://acme-eip-ai.services.ai.azure.com/api/projects/acme/openai/v1/")]
    public void ResolveAzureBaseUrl_AppendsTheV1Path_FromTheEndpoint(string endpoint, string expected)
    {
        var uri = AiClientFactory.ResolveAzureBaseUrl(null, allowPrivateNetwork: false, endpoint);

        Assert.Equal(expected, uri.AbsoluteUri);
    }

    [Fact]
    public void ResolveAzureBaseUrl_ABaseUrlOverridesTheEndpoint_AndIsGuarded()
    {
        var uri = AiClientFactory.ResolveAzureBaseUrl("https://gateway.acme-co.example/azure", allowPrivateNetwork: false, "https://acme-eip-ai.openai.azure.com/");
        Assert.Equal("https://gateway.acme-co.example/azure/openai/v1/", uri.AbsoluteUri);

        Assert.Throws<AiConfigurationException>(() => AiClientFactory.ResolveAzureBaseUrl("http://gateway.acme-co.example/azure", allowPrivateNetwork: false, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://acme-eip-ai.openai.azure.com/")]
    public void ResolveAzureBaseUrl_AnEndpointThatIsNotHttp_IsRefused(string? endpoint)
    {
        Assert.Throws<AiConfigurationException>(() => AiClientFactory.ResolveAzureBaseUrl(null, allowPrivateNetwork: false, endpoint));
    }

    // ----- Config warnings and model -----

    [Fact]
    public void GetConfigWarnings_AnUnsupportedProvider_IsOneInfoNote_ThatDoesNotEchoTheValue()
    {
        var warnings = AiClientFactory.GetConfigWarnings(new AIConfig { Enabled = true, Provider = "mistral" });

        var warning = Assert.Single(warnings);
        Assert.StartsWith("ai.provider:", warning);
        Assert.Contains("AI review skipped", warning);
        Assert.DoesNotContain("mistral", warning);

        var findings = ConfigFindings.FromWarnings(warnings).ToList();
        var finding = Assert.Single(findings);
        Assert.Equal(GateLogic.ConfigurationRule, finding.Rule);
        Assert.Equal(Severity.Info, finding.Severity);
    }

    [Fact]
    public void GetConfigWarnings_ARefusedBaseUrl_IsANote_ThatDoesNotEchoTheUrl()
    {
        var warnings = AiClientFactory.GetConfigWarnings(new AIConfig { Enabled = true, BaseUrl = "https://169.254.169.254/secret-path" });

        var warning = Assert.Single(warnings, w => w.StartsWith("ai.baseUrl:", StringComparison.Ordinal));
        Assert.Contains(AiEndpointGuard.LinkLocal, warning);
        Assert.DoesNotContain("secret-path", warning);
    }

    [Fact]
    public void GetConfigWarnings_AValidBaseUrl_AddsNoProviderOrBaseUrlNote()
    {
        var warnings = AiClientFactory.GetConfigWarnings(new AIConfig { Enabled = true, BaseUrl = "https://gateway.acme-co.example/azure" });

        Assert.DoesNotContain(warnings, w => w.StartsWith("ai.provider:", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => w.StartsWith("ai.baseUrl:", StringComparison.Ordinal));
    }

    private static Func<string, string?> Env(string? endpoint, string? key) =>
        name => name switch
        {
            "AZURE_AI_ENDPOINT" => endpoint,
            "AZURE_AI_KEY" => key,
            _ => null
        };

    [Fact]
    public void GetConfigWarnings_AValidBaseUrl_NeedsOnlyTheKey_SoAMissingEndpointVariableIsNoNote()
    {
        var config = new AIConfig { Enabled = true, BaseUrl = "https://gateway.acme-co.example/azure" };

        Assert.Empty(AiClientFactory.GetConfigWarnings(config, Env(endpoint: null, key: "test-key")));

        var noKey = Assert.Single(AiClientFactory.GetConfigWarnings(config, Env(endpoint: null, key: null)));
        Assert.Contains("AZURE_AI_KEY", noKey);
        Assert.DoesNotContain("AZURE_AI_ENDPOINT", noKey);
    }

    [Fact]
    public void GetConfigWarnings_WithoutABaseUrl_NeedsTheEndpointAndTheKey()
    {
        var config = new AIConfig { Enabled = true };

        Assert.Empty(AiClientFactory.GetConfigWarnings(config, Env("https://acme-eip-ai.openai.azure.com/", "test-key")));

        var noEndpoint = Assert.Single(AiClientFactory.GetConfigWarnings(config, Env(endpoint: " ", key: "test-key")));
        Assert.Contains("AZURE_AI_ENDPOINT or AZURE_AI_KEY not set", noEndpoint);
        var noKey = Assert.Single(AiClientFactory.GetConfigWarnings(config, Env(endpoint: "https://acme-eip-ai.openai.azure.com/", key: null)));
        Assert.Contains("AZURE_AI_ENDPOINT or AZURE_AI_KEY not set", noKey);
    }

    [Fact]
    public void ResolveModel_TakesTheDeploymentVariableForAzureOpenAi_ElseThePolicyModel()
    {
        var previous = Environment.GetEnvironmentVariable("AZURE_AI_DEPLOYMENT");
        try
        {
            var config = new AIConfig { Enabled = true, Deployment = "policy-model" };

            Environment.SetEnvironmentVariable("AZURE_AI_DEPLOYMENT", null);
            Assert.Equal("policy-model", AiClientFactory.ResolveModel(config));
            Assert.Equal("policy-model", config.Model);

            Environment.SetEnvironmentVariable("AZURE_AI_DEPLOYMENT", "env-deployment");
            Assert.Equal("env-deployment", AiClientFactory.ResolveModel(config));

            Environment.SetEnvironmentVariable("AZURE_AI_DEPLOYMENT", "  ");
            Assert.Equal("policy-model", AiClientFactory.ResolveModel(config));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AZURE_AI_DEPLOYMENT", previous);
        }
    }

    // ----- SDK options: network timeout and retries -----

    [Fact]
    public void BuildClientOptions_SetsTheEndpoint_ANetworkTimeoutAboveTheCallTimeout_AndABoundedRetryPolicy()
    {
        var baseUrl = new Uri("https://acme-eip-ai.openai.azure.com/openai/v1/");

        var options = AiClientFactory.BuildClientOptions(baseUrl, TimeSpan.FromSeconds(300));

        Assert.Equal(baseUrl, options.Endpoint);
        Assert.Equal(TimeSpan.FromSeconds(300) + AiClientFactory.NetworkTimeoutMargin, options.NetworkTimeout);
        Assert.True(options.NetworkTimeout > TimeSpan.FromSeconds(300));
        Assert.IsType<ClientRetryPolicy>(options.RetryPolicy);
        Assert.Equal(2, AiClientFactory.MaxSdkRetries);
    }

    [Fact]
    public void BuildClientOptions_AZeroTimeout_UsesTheFallbackTimeoutOfTheAdapter()
    {
        var options = AiClientFactory.BuildClientOptions(new Uri("https://acme-eip-ai.openai.azure.com/openai/v1/"), TimeSpan.Zero);

        Assert.Equal(MeaiAiChatClient.FallbackTimeout + AiClientFactory.NetworkTimeoutMargin, options.NetworkTimeout);
    }

    // ----- Adapter: request mapping, usage, timeout -----

    [Fact]
    public void Complete_SendsTheSystemAndUserMessages_AsJsonObjectMode_WithTheTokenLimit()
    {
        var stub = StubChatClient.Replying(FindingsReply);
        var client = new MeaiAiChatClient("azure-openai", stub, TimeSpan.FromSeconds(30));

        var response = client.Complete(new AiChatRequest("my-deployment", "system text", "user text", 777, TimeSpan.FromSeconds(30)));

        Assert.Equal(FindingsReply, response.Text);
        Assert.Equal(2, stub.LastMessages.Count);
        Assert.Equal(ChatRole.System, stub.LastMessages[0].Role);
        Assert.Equal("system text", stub.LastMessages[0].Text);
        Assert.Equal(ChatRole.User, stub.LastMessages[1].Role);
        Assert.Equal("user text", stub.LastMessages[1].Text);
        var options = stub.LastOptions!;
        Assert.Equal(777, options.MaxOutputTokens);
        Assert.Equal("my-deployment", options.ModelId);
        var format = Assert.IsType<ChatResponseFormatJson>(options.ResponseFormat);
        Assert.Null(format.Schema);
    }

    [Fact]
    public void Complete_TheFourArgumentOverload_UsesTheDefaultTimeoutOfTheClient()
    {
        var stub = StubChatClient.Replying("{}");
        var client = new MeaiAiChatClient("azure-openai", stub, TimeSpan.FromSeconds(30));

        var response = client.Complete("m", "s", "u", 10);

        Assert.Equal("{}", response.Text);
        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public void MapUsage_MapsInputAndOutputTokens()
    {
        var usage = MeaiAiChatClient.MapUsage(new UsageDetails { InputTokenCount = 1200, OutputTokenCount = 300 });

        Assert.Equal(1200, usage.InputTokens);
        Assert.Equal(300, usage.OutputTokens);
    }

    [Fact]
    public void MapUsage_MissingUsageOrCounts_StayNull()
    {
        var none = MeaiAiChatClient.MapUsage(null);
        var partial = MeaiAiChatClient.MapUsage(new UsageDetails { InputTokenCount = 50 });

        Assert.Null(none.InputTokens);
        Assert.Null(none.OutputTokens);
        Assert.Equal(50, partial.InputTokens);
        Assert.Null(partial.OutputTokens);
    }

    [Fact]
    public void MapUsage_SaturatesAnOversizedCount_AndFloorsANegativeOne()
    {
        var usage = MeaiAiChatClient.MapUsage(new UsageDetails { InputTokenCount = 5_000_000_000L, OutputTokenCount = -4 });

        Assert.Equal(int.MaxValue, usage.InputTokens);
        Assert.Equal(0, usage.OutputTokens);
    }

    [Fact]
    public void Complete_ReturnsTheUsageTheModelReported()
    {
        var stub = StubChatClient.Replying(FindingsReply, new UsageDetails { InputTokenCount = 1200, OutputTokenCount = 300 });
        var client = new MeaiAiChatClient("azure-openai", stub, TimeSpan.FromSeconds(30));

        var response = client.Complete("m", "s", "u", 10);

        Assert.Equal(1200, response.Usage.InputTokens);
        Assert.Equal(300, response.Usage.OutputTokens);
    }

    [Fact]
    public void Complete_ACallThatHonoursTheToken_IsCancelledAtTheTimeout()
    {
        var client = new MeaiAiChatClient("azure-openai", StubChatClient.Hanging(), TimeSpan.FromSeconds(60));
        var timer = Stopwatch.StartNew();

        Assert.ThrowsAny<TimeoutException>(() =>
        {
            client.Complete(new AiChatRequest("m", "s", "u", 10, TimeSpan.FromMilliseconds(200)));
        });

        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30), "the call must stop at the timeout, not at the default");
    }

    [Fact]
    public void Complete_ACallThatIgnoresTheToken_StillStopsAtTheTimeout()
    {
        var client = new MeaiAiChatClient("azure-openai", StubChatClient.Deaf(), TimeSpan.FromSeconds(60));
        var timer = Stopwatch.StartNew();

        Assert.ThrowsAny<TimeoutException>(() =>
        {
            client.Complete(new AiChatRequest("m", "s", "u", 10, TimeSpan.FromMilliseconds(200)));
        });

        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30), "the call must stop at the timeout, not at the default");
    }

    [Fact]
    public void Complete_ALateFaultAfterTheTimeout_IsObserved()
    {
        var marker = $"late-fault-{Guid.NewGuid():N}";
        var unobserved = new List<string>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            lock (unobserved)
                unobserved.Add(e.Exception.ToString());
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            TimeOutThenFault(marker);
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            lock (unobserved)
                Assert.DoesNotContain(unobserved, text => text.Contains(marker, StringComparison.Ordinal));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    /// <summary>Runs in its own frame so that no local keeps the abandoned task alive when the caller collects garbage.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TimeOutThenFault(string marker)
    {
        var source = new TaskCompletionSource<ChatResponse>();
        var client = new MeaiAiChatClient("azure-openai", new StubChatClient((_, _, _) => source.Task), TimeSpan.FromSeconds(60));

        Assert.ThrowsAny<TimeoutException>(() =>
        {
            client.Complete(new AiChatRequest("m", "s", "u", 10, TimeSpan.FromMilliseconds(100)));
        });

        source.SetException(new InvalidOperationException(marker));
    }

    [Fact]
    public void Complete_AnErrorFromTheClient_PassesThrough()
    {
        var stub = new StubChatClient((_, _, _) => throw new InvalidOperationException("boom"));
        var client = new MeaiAiChatClient("azure-openai", stub, TimeSpan.FromSeconds(30));

        Assert.Throws<InvalidOperationException>(() =>
        {
            client.Complete("m", "s", "u", 10);
        });
    }

    // ----- Plugin: audit through the adapter -----

    [Fact]
    public void Review_ThroughTheAdapter_AuditsProviderFromTheFactoryModelFromConfigAndUsage()
    {
        var stub = StubChatClient.Replying(FindingsReply, new UsageDetails { InputTokenCount = 900, OutputTokenCount = 120 });
        var client = new MeaiAiChatClient("azure-openai", stub, TimeSpan.FromSeconds(30));
        var context = Context();

        var findings = new AICodeReviewPlugin().Review(context, new AIConfig { Enabled = true }, "configured-model", [], client);

        var finding = Assert.Single(findings);
        Assert.Equal("AI-Security", finding.Rule);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Completed, call.Status);
        Assert.Equal("azure-openai", call.Provider);
        Assert.Equal("configured-model", call.Model);
        Assert.Equal(900, call.Usage!.InputTokens);
        Assert.Equal(120, call.Usage.OutputTokens);
        var options = stub.LastOptions!;
        Assert.Equal("configured-model", options.ModelId);
        Assert.Equal(4096, options.MaxOutputTokens);
    }

    [Fact]
    public void Review_ThroughTheAdapter_ASeededSecretNeverReachesTheRequest()
    {
        // Built from two parts so that no complete key sits in the source.
        var awsKey = "AKIA" + "IOSFODNN7EXAMPLE";
        var token = "ghp_" + "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghij";
        IReadOnlyList<SecretPattern> patterns =
        [
            new SecretPattern("aws-access-key", "AKIA[0-9A-Z]{16}"),
            new SecretPattern("github-pat", "ghp_[A-Za-z0-9]{36,}")
        ];
        var stub = StubChatClient.Replying("""{"findings": []}""");
        var client = new MeaiAiChatClient("azure-openai", stub, TimeSpan.FromSeconds(30));
        var context = new ReviewContext
        {
            RepoRoot = ".",
            UnifiedDiff = $"+++ b/src/a.cs\n+var key = \"{awsKey}\";\n+var mail = \"dev@acme-co.example\";\n",
            PrTitle = $"Rotate {awsKey}",
            PrBody = $"The token {token} was pasted here",
            LinkedWorkItemSummary = new LinkedWorkItemSummary
            {
                Primary = [new WorkItemRef(42, $"Leaked {token}", "Bug", "Active", null)],
                RecentComments = [new WorkItemCommentRef($"The old key was {awsKey}", "alice", DateTimeOffset.UtcNow)]
            }
        };

        new AICodeReviewPlugin().Review(context, new AIConfig { Enabled = true }, "configured-model", patterns, client);

        Assert.Equal(1, stub.Calls);
        var everythingSent = string.Join("\n", stub.LastMessages.Select(m => m.Text));
        Assert.DoesNotContain(awsKey, everythingSent);
        Assert.DoesNotContain("IOSFODNN7EXAMPLE", everythingSent);
        Assert.DoesNotContain(token, everythingSent);
        Assert.DoesNotContain("ABCDEFGHIJKLMNOPQRSTUVWXYZ", everythingSent);
        Assert.DoesNotContain("dev@acme-co.example", everythingSent);
        Assert.Contains("[REDACTED:aws-access-key]", everythingSent);
        Assert.Contains("[REDACTED:github-pat]", everythingSent);
        Assert.Contains("[REDACTED:email]", everythingSent);
    }

    [Fact]
    public void Review_ACallThatTimesOut_IsCancelledAndAuditedAsFailed()
    {
        var client = new MeaiAiChatClient("azure-openai", StubChatClient.Hanging(), TimeSpan.FromSeconds(60));
        var context = Context();
        var config = new AIConfig { Enabled = true, TimeoutSeconds = 1 };
        var timer = Stopwatch.StartNew();

        var findings = new AICodeReviewPlugin().Review(context, config, "configured-model", [], client);

        Assert.Empty(findings);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30));
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Failed, call.Status);
        Assert.Equal("azure-openai", call.Provider);
        Assert.Equal("configured-model", call.Model);
        Assert.Null(call.Usage);
    }

    // ----- Plugin: policy reaches the factory -----

    [Fact]
    public void Run_PassesTheProviderModelTimeoutAndBaseUrlFromThePolicyToTheFactory()
    {
        var previous = Environment.GetEnvironmentVariable("AZURE_AI_DEPLOYMENT");
        var path = Path.Combine(Path.GetTempPath(), $"eip-test-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, """
            schemaVersion: "1.0"
            ai:
              enabled: true
              provider: Azure-OpenAI
              model: policy-model
              baseUrl: https://gateway.acme-co.example/azure
              allowPrivateNetwork: false
              timeoutSeconds: 15
            """);
        try
        {
            Environment.SetEnvironmentVariable("AZURE_AI_DEPLOYMENT", null);
            AiProviderConfig? seen = null;
            var stub = StubChatClient.Replying("""{"findings": []}""");
            var plugin = new AICodeReviewPlugin(config =>
            {
                seen = config;
                return new MeaiAiChatClient("azure-openai", stub, config.Timeout);
            });
            var context = Context(path);

            var findings = plugin.Run(context);

            Assert.Empty(findings);
            Assert.NotNull(seen);
            Assert.Equal("azure-openai", seen.Provider);
            Assert.Equal("policy-model", seen.Model);
            Assert.Equal(TimeSpan.FromSeconds(15), seen.Timeout);
            Assert.Equal("https://gateway.acme-co.example/azure", seen.BaseUrl);
            Assert.False(seen.AllowPrivateNetwork);
            Assert.Equal(AiAuditStatus.Completed, context.AiAudit.Call!.Status);
            Assert.Equal("policy-model", context.AiAudit.Call.Model);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AZURE_AI_DEPLOYMENT", previous);
            File.Delete(path);
        }
    }

    [Fact]
    public void Run_AnUnsupportedProvider_SkipsTheCall_AndRecordsNothing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-test-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, """
            schemaVersion: "1.0"
            ai:
              enabled: true
              provider: mistral
            """);
        try
        {
            var context = Context(path);

            var findings = new AICodeReviewPlugin().Run(context);

            Assert.Empty(findings);
            Assert.Null(context.AiAudit.Call);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ----- Package versions -----

    [Fact]
    public void ClientPackages_Load_AndEachReferencedVersionIsSatisfiedByTheLoadedOne()
    {
        // Touching one type per package loads the assembly, so a version mismatch between the adapter and its dependencies fails here.
        var abstractions = typeof(IChatClient).Assembly;
        var adapter = typeof(OpenAIClientExtensions).Assembly;
        var openAi = typeof(global::OpenAI.OpenAIClient).Assembly;
        var clientModel = typeof(global::System.ClientModel.ApiKeyCredential).Assembly;
        var plugin = typeof(AiClientFactory).Assembly;

        AssertLoadedSatisfiesReference(adapter, abstractions);
        AssertLoadedSatisfiesReference(adapter, openAi);
        AssertLoadedSatisfiesReference(openAi, clientModel);
        AssertLoadedSatisfiesReference(plugin, abstractions);
        AssertLoadedSatisfiesReference(plugin, adapter);
        AssertLoadedSatisfiesReference(plugin, openAi);

        var anthropic = typeof(global::Anthropic.AnthropicClient).Assembly;
        AssertLoadedSatisfiesReference(anthropic, abstractions);
        AssertLoadedSatisfiesReference(plugin, anthropic);
    }

    private static void AssertLoadedSatisfiesReference(Assembly consumer, Assembly loaded)
    {
        var loadedName = loaded.GetName();
        var reference = consumer.GetReferencedAssemblies().Single(r => r.Name == loadedName.Name);
        Assert.True(
            loadedName.Version!.CompareTo(reference.Version!) >= 0,
            $"{consumer.GetName().Name} references {reference.Name} {reference.Version}, but {loadedName.Version} is loaded");
    }
}
