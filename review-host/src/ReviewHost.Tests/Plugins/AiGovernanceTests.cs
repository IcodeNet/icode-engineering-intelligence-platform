using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>
/// The governance keys <c>ai.allowedProviders</c>, <c>ai.allowedModels</c> and <c>ai.allowedHosts</c>: matching, the refusal of each, the notes, the audit record and the policy reading.
/// A stub client stands in for the model, so no test makes a network call and none needs an environment variable.
/// </summary>
public class AiGovernanceTests
{
    private const string Diff = "+++ b/src/a.cs\n+var x = 1;\n";

    private sealed class CountingClient : IAiChatClient
    {
        public string Provider => "stub-provider";
        public int Calls { get; private set; }

        public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens)
        {
            Calls++;
            return new AiChatResponse("""{"findings": []}""", new AiUsage(10, 5));
        }
    }

    private static ReviewContext Context() => new() { RepoRoot = ".", UnifiedDiff = Diff };

    private static AiCallRecord ReviewAndGetRecord(AIConfig config, string model, CountingClient stub, out int factoryCalls)
    {
        var context = Context();
        var created = 0;
        var plugin = new AICodeReviewPlugin(_ =>
        {
            created++;
            return stub;
        });

        var findings = plugin.Review(context, config, model, [], stub);

        Assert.Empty(findings);
        factoryCalls = created;
        return Assert.IsType<AiCallRecord>(context.AiAudit.Call);
    }

    // ----- matching -----

    [Theory]
    [InlineData("gpt-4o", "gpt-4o", true)]
    [InlineData("GPT-4O", "gpt-4o", true)]
    [InlineData(" gpt-4o ", "gpt-4o", true)]
    [InlineData("gpt-4o", "gpt-4o-mini", false)]
    [InlineData("gpt-4o*", "gpt-4o", true)]
    [InlineData("gpt-4o*", "gpt-4o-mini", true)]
    [InlineData("gpt-4o*", "GPT-4O-2024", true)]
    [InlineData("gpt-4o*", "gpt-4", false)]
    [InlineData("gpt-4o*", "my-gpt-4o", false)]
    [InlineData("*", "anything-at-all", true)]
    [InlineData("*gpt", "my-gpt", false)]
    [InlineData("gpt-*-mini", "gpt-4o-mini", false)]
    [InlineData("gpt-4o**", "gpt-4o-mini", false)]
    [InlineData("", "gpt-4o", false)]
    public void MatchesModel_IsAnExactNameOrAPrefixWithOneTrailingStar(string entry, string model, bool expected)
    {
        Assert.Equal(expected, AiGovernance.MatchesModel(entry, model));
    }

    [Fact]
    public void IsModelAllowed_AnEmptyListRestrictsNothing_AndAnEmptyModelMatchesNoEntry()
    {
        Assert.True(AiGovernance.IsModelAllowed([], "any-model"));
        Assert.True(AiGovernance.IsModelAllowed([], ""));
        Assert.False(AiGovernance.IsModelAllowed(["*"], ""));
        Assert.False(AiGovernance.IsModelAllowed(["*"], null));
        Assert.True(AiGovernance.IsModelAllowed(["claude-example-*", "gpt-4o"], "gpt-4o"));
        Assert.False(AiGovernance.IsModelAllowed(["claude-example-*", "gpt-4o"], "gpt-5"));
    }

    [Fact]
    public void IsProviderAllowed_ComparesInCanonicalForm_AndAnEmptyListRestrictsNothing()
    {
        Assert.True(AiGovernance.IsProviderAllowed([], "anything"));
        Assert.True(AiGovernance.IsProviderAllowed(["anthropic"], " Anthropic "));
        Assert.True(AiGovernance.IsProviderAllowed([" OpenAI "], "openai"));
        Assert.False(AiGovernance.IsProviderAllowed(["anthropic"], "openai"));
        Assert.False(AiGovernance.IsProviderAllowed(["anthropic"], "anthropic-gateway"));
        // A missing provider is the default provider.
        Assert.True(AiGovernance.IsProviderAllowed(["azure-openai"], null));
        Assert.False(AiGovernance.IsProviderAllowed(["anthropic"], ""));
        Assert.False(AiGovernance.IsProviderAllowed([""], "anthropic"));
    }

    // ----- the three refusals, through the review -----

    [Fact]
    public void Review_AProviderOutsideAllowedProviders_MakesNoCall_AndAuditsSkippedWithTheReason()
    {
        var stub = new CountingClient();
        var config = new AIConfig { Enabled = true, Provider = "openai", AllowedProviders = ["anthropic"] };

        var record = ReviewAndGetRecord(config, "gpt-4o", stub, out var factoryCalls);

        Assert.Equal(0, stub.Calls);
        Assert.Equal(0, factoryCalls);
        Assert.Equal(AiAuditStatus.Skipped, record.Status);
        Assert.Equal("provider-not-allowed", record.Reason);
        Assert.Equal("openai", record.Provider);
        Assert.Equal("gpt-4o", record.Model);
        Assert.Null(record.Attempts);
        Assert.Null(record.Usage);
        Assert.Null(record.Chain);
    }

    [Fact]
    public void Review_AModelOutsideAllowedModels_MakesNoCall_AndAuditsSkippedWithTheReason()
    {
        var stub = new CountingClient();
        var config = new AIConfig { Enabled = true, Provider = "openai", AllowedModels = ["gpt-4o*", "claude-example-model"] };

        var record = ReviewAndGetRecord(config, "gpt-5-preview", stub, out _);

        Assert.Equal(0, stub.Calls);
        Assert.Equal(AiAuditStatus.Skipped, record.Status);
        Assert.Equal("model-not-allowed", record.Reason);
    }

    [Fact]
    public void Review_AHostOutsideAllowedHosts_MakesNoCall_AndAuditsSkippedWithTheReason()
    {
        var stub = new CountingClient();
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai-compatible",
            BaseUrl = "https://other.acme-co.example/v1",
            AllowedHosts = ["models.acme-co.example"]
        };

        var record = ReviewAndGetRecord(config, "acme-review-model", stub, out _);

        Assert.Equal(0, stub.Calls);
        Assert.Equal(AiAuditStatus.Skipped, record.Status);
        Assert.Equal("host-not-allowed", record.Reason);
    }

    [Fact]
    public void Review_AListedProviderModelAndHost_Calls()
    {
        var stub = new CountingClient();
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai-compatible",
            BaseUrl = "https://models.acme-co.example/v1",
            AllowedHosts = ["models.acme-co.example"],
            AllowedProviders = ["openai-compatible"],
            AllowedModels = ["acme-review-*"]
        };

        var context = Context();
        new AICodeReviewPlugin().Review(context, config, "acme-review-model", [], stub);

        Assert.Equal(1, stub.Calls);
        Assert.Equal(AiAuditStatus.Completed, context.AiAudit.Call!.Status);
    }

    [Fact]
    public void Review_TheProviderIsCheckedBeforeTheModel_AndTheModelBeforeTheHost()
    {
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai-compatible",
            BaseUrl = "https://other.acme-co.example/v1",
            AllowedHosts = ["models.acme-co.example"],
            AllowedProviders = ["anthropic"],
            AllowedModels = ["claude-example-*"]
        };

        Assert.Equal("provider-not-allowed", ReviewAndGetRecord(config, "acme-review-model", new CountingClient(), out _).Reason);
        Assert.Equal("model-not-allowed", ReviewAndGetRecord(config with { AllowedProviders = [] }, "acme-review-model", new CountingClient(), out _).Reason);
        Assert.Equal("host-not-allowed", ReviewAndGetRecord(config with { AllowedProviders = [], AllowedModels = [] }, "acme-review-model", new CountingClient(), out _).Reason);
    }

    [Fact]
    public void Review_ARefusedValueFromThePolicy_IsSanitisedInTheAudit()
    {
        var stub = new CountingClient();
        var config = new AIConfig { Enabled = true, Provider = "evil\nprovider-" + new string('x', 80), AllowedProviders = ["anthropic"] };

        var record = ReviewAndGetRecord(config, "model\r\nname", stub, out _);

        Assert.DoesNotContain('\n', record.Provider);
        Assert.DoesNotContain('\r', record.Model);
        Assert.True(record.Provider.Length <= 44);
    }

    // ----- the host rules -----

    [Theory]
    [InlineData("openai", null, new[] { "models.acme-co.example" }, "host-not-allowed")]
    [InlineData("openai", null, new[] { "api.openai.com" }, null)]
    [InlineData("openai", null, new string[0], null)]
    [InlineData("anthropic", null, new[] { "models.acme-co.example" }, "host-not-allowed")]
    [InlineData("anthropic", null, new[] { "API.Anthropic.com" }, null)]
    [InlineData("anthropic", "https://claude.acme-co.example/anthropic", new string[0], "host-not-allowed")]
    [InlineData("anthropic", "https://claude.acme-co.example/anthropic", new[] { "claude.acme-co.example" }, null)]
    [InlineData("openai-compatible", "https://models.acme-co.example/v1", new string[0], "host-not-allowed")]
    [InlineData("openai-compatible", "https://models.acme-co.example/v1", new[] { "other.acme-co.example" }, "host-not-allowed")]
    [InlineData("openai-compatible", "https://models.acme-co.example:8443/v1", new[] { "models.acme-co.example" }, null)]
    [InlineData("openai-compatible", null, new[] { "models.acme-co.example" }, null)]
    [InlineData("azure-openai", null, new[] { "models.acme-co.example" }, null)]
    [InlineData("azure-openai", "https://gateway.acme-co.example/azure", new string[0], null)]
    [InlineData("azure-openai", "https://gateway.acme-co.example/azure", new[] { "other.acme-co.example" }, "host-not-allowed")]
    // A URL the endpoint guard refuses is the guard's refusal, not a host refusal.
    [InlineData("openai-compatible", "http://models.acme-co.example/v1", new[] { "other.acme-co.example" }, null)]
    [InlineData("openai-compatible", "https://127.0.0.1/v1", new[] { "other.acme-co.example" }, null)]
    // An unsupported provider is reported by the factory.
    [InlineData("something-else", "https://models.acme-co.example/v1", new[] { "other.acme-co.example" }, null)]
    public void CheckHost_AppliesTheHostRulesOfEachProvider(string provider, string? baseUrl, string[] allowedHosts, string? expectedReason)
    {
        var refusal = AiGovernance.CheckHost(provider, baseUrl, false, allowedHosts);

        Assert.Equal(expectedReason, refusal?.Reason);
    }

    // ----- the Azure endpoint variable -----

    [Theory]
    [InlineData("https://acme-eip-ai.openai.azure.com/", new[] { "acme-eip-ai.openai.azure.com" }, null)]
    [InlineData("https://ACME-EIP-AI.openai.azure.com/", new[] { "acme-eip-ai.openai.azure.com" }, null)]
    [InlineData("https://acme-eip-ai.openai.azure.com/", new[] { "other.acme-co.example" }, "host-not-allowed")]
    // An empty list restricts nothing for azure-openai.
    [InlineData("https://acme-eip-ai.openai.azure.com/", new string[0], null)]
    // A missing or unusable endpoint is the factory's note, not a host refusal.
    [InlineData(null, new[] { "other.acme-co.example" }, null)]
    [InlineData("not a url", new[] { "other.acme-co.example" }, null)]
    public void CheckHost_AzureWithoutABaseUrl_ChecksTheHostOfTheEndpointVariable(string? endpoint, string[] allowedHosts, string? expectedReason)
    {
        var refusal = AiGovernance.CheckHost("azure-openai", null, false, allowedHosts, endpoint);

        Assert.Equal(expectedReason, refusal?.Reason);
    }

    [Fact]
    public void Check_ReadsTheEndpointVariable_OnlyWhenAListIsSetAndNoBaseUrlIs()
    {
        var read = 0;
        string? Env(string name)
        {
            read++;
            return name == "AZURE_AI_ENDPOINT" ? "https://acme-eip-ai.openai.azure.com/" : null;
        }

        var listed = new AIConfig { Enabled = true, AllowedHosts = ["acme-eip-ai.openai.azure.com"] };
        var unlisted = new AIConfig { Enabled = true, AllowedHosts = ["other.acme-co.example"] };

        Assert.Null(AiGovernance.Check(listed, "azure-openai", "gpt-4o", null, Env));
        Assert.Equal("host-not-allowed", AiGovernance.Check(unlisted, "azure-openai", "gpt-4o", null, Env)?.Reason);
        Assert.Equal(2, read);
        Assert.Null(AiGovernance.Check(new AIConfig { Enabled = true }, "azure-openai", "gpt-4o", null, Env));
        Assert.Equal(2, read);
    }

    [Fact]
    public void GetConfigWarnings_AzureWithAnEndpointHostOutsideTheList_IsOneNoteThatNamesTheVariable()
    {
        var config = new AIConfig { Enabled = true, AllowedHosts = ["other.acme-co.example"] };

        string? Env(string name) => name switch
        {
            "AZURE_AI_ENDPOINT" => "https://acme-eip-ai.openai.azure.com/",
            "AZURE_AI_KEY" => "test-value",
            _ => null
        };

        var note = Assert.Single(AiClientFactory.GetConfigWarnings(config, Env));

        Assert.Equal("ai.allowedHosts: the host of AZURE_AI_ENDPOINT is not listed; AI review skipped.", note);
        Assert.DoesNotContain("acme-eip-ai", note);
        Assert.Empty(AiClientFactory.GetConfigWarnings(config with { AllowedHosts = ["acme-eip-ai.openai.azure.com"] }, Env));
        Assert.Empty(AiClientFactory.GetConfigWarnings(config with { AllowedHosts = [] }, Env));
    }

    [Fact]
    public void ResolveAzureBaseUrl_AnEndpointHostOutsideTheList_IsRefused_AndAListedOneIsUsed()
    {
        var refused = Assert.Throws<AiConfigurationException>(() =>
            AiClientFactory.ResolveAzureBaseUrl(null, false, "https://acme-eip-ai.openai.azure.com/", ["other.acme-co.example"]));
        Assert.Contains("AZURE_AI_ENDPOINT", refused.Message);
        Assert.DoesNotContain("acme-eip-ai", refused.Message);

        var uri = AiClientFactory.ResolveAzureBaseUrl(null, false, "https://acme-eip-ai.openai.azure.com/", ["acme-eip-ai.openai.azure.com"]);
        Assert.Equal("https://acme-eip-ai.openai.azure.com/openai/v1/", uri.ToString());
    }

    // ----- the notes -----

    private static Func<string, string?> NoEnvironment => _ => null;

    private static Func<string, string?> KeysSet => name => name is "OPENAI_API_KEY" or "ANTHROPIC_API_KEY" or "AZURE_AI_KEY" or "AZURE_AI_ENDPOINT" ? "test-value" : null;

    [Fact]
    public void GetConfigWarnings_AProviderOutsideTheList_IsOneNoteThatNamesTheKeyOnly()
    {
        var config = new AIConfig { Enabled = true, Provider = "openai", AllowedProviders = ["anthropic"] };

        var note = Assert.Single(AiClientFactory.GetConfigWarnings(config, NoEnvironment));

        Assert.Equal("ai.allowedProviders: the provider is not listed; AI review skipped.", note);
    }

    [Fact]
    public void GetConfigWarnings_AModelOutsideTheList_IsOneNoteThatNamesTheKeyOnly()
    {
        var config = new AIConfig { Enabled = true, Provider = "openai", Deployment = "gpt-5-preview", AllowedModels = ["gpt-4o*"] };

        var note = Assert.Single(AiClientFactory.GetConfigWarnings(config, KeysSet));

        Assert.Equal("ai.allowedModels: the model is not listed; AI review skipped.", note);
        Assert.Empty(AiClientFactory.GetConfigWarnings(config with { Deployment = "gpt-4o-mini" }, KeysSet));
    }

    [Fact]
    public void GetConfigWarnings_TheEnvironmentDeploymentOfAzureIsTheModelThatTheListChecks()
    {
        var config = new AIConfig { Enabled = true, Deployment = "gpt-4o", AllowedModels = ["gpt-4o"] };

        string? Env(string name) => name switch
        {
            "AZURE_AI_DEPLOYMENT" => "unlisted-deployment",
            "AZURE_AI_KEY" or "AZURE_AI_ENDPOINT" => "test-value",
            _ => null
        };

        Assert.Equal("ai.allowedModels: the model is not listed; AI review skipped.", Assert.Single(AiClientFactory.GetConfigWarnings(config, Env)));
    }

    [Fact]
    public void GetConfigWarnings_NoNoteEchoesAPolicyValue()
    {
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "secret-looking-provider",
            AllowedProviders = ["anthropic"],
            AllowedModels = ["secret-looking-model-*"],
            Fallback = [new AiFallbackEntry("secret-looking-fallback", "secret-looking-model", "https://secret-looking-host.example/v1")]
        };

        foreach (var note in AiClientFactory.GetConfigWarnings(config, NoEnvironment))
            Assert.DoesNotContain("secret-looking", note);
    }

    [Fact]
    public void GetConfigWarnings_AFallbackEntryThatTheListsRefuse_IsANoteThatNamesItsPosition()
    {
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai",
            AllowedProviders = ["openai"],
            Fallback = [new AiFallbackEntry("anthropic", "claude-example-model")]
        };

        var note = Assert.Single(AiClientFactory.GetConfigWarnings(config, KeysSet));

        Assert.Equal("ai.fallback[0]: ai.allowedProviders: the provider is not listed; the entry is not used.", note);
    }

    [Fact]
    public void GetConfigWarnings_AFallbackEntryWithoutItsKey_IsANote_AndTheKeyOfAnotherProviderDoesNotCountForIt()
    {
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai",
            Fallback = [new AiFallbackEntry("anthropic", "claude-example-model")]
        };

        // Only the key of the policy provider is set.
        string? Env(string name) => name == "OPENAI_API_KEY" ? "test-value" : null;

        var note = Assert.Single(AiClientFactory.GetConfigWarnings(config, Env));

        Assert.Equal("ai.fallback[0]: AI code review enabled in policy but ANTHROPIC_API_KEY not set; the entry is not used.", note);
    }

    [Fact]
    public void GetConfigWarnings_AFallbackEntryWithAHostOutsideTheList_IsANote()
    {
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai",
            AllowedHosts = ["api.openai.com"],
            Fallback = [new AiFallbackEntry("openai-compatible", "acme-review-model", "https://other.acme-co.example/v1")]
        };

        var note = Assert.Single(AiClientFactory.GetConfigWarnings(config, KeysSet));

        Assert.StartsWith("ai.fallback[0]: ai.baseUrl: not allowed", note);
        Assert.EndsWith("; the entry is not used.", note);
    }

    [Fact]
    public void GetConfigWarnings_ACapWithoutBothRates_IsANote()
    {
        var config = new AIConfig { Enabled = true, Provider = "openai", MaxCostPerRun = 0.5m };

        var note = Assert.Single(AiClientFactory.GetConfigWarnings(config, KeysSet));
        Assert.StartsWith("ai.maxCostPerRun:", note);
        Assert.Single(AiClientFactory.GetConfigWarnings(config with { CostPerMillionInputTokens = 2.5m }, KeysSet));
        Assert.Empty(AiClientFactory.GetConfigWarnings(config with { CostPerMillionInputTokens = 2.5m, CostPerMillionOutputTokens = 10m }, KeysSet));
    }

    // ----- the plugin end to end, from a policy file -----

    private static string WritePolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-test-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public void Run_ARefusedProvider_BuildsNoClient_NeedsNoCredentials_AndAuditsSkipped()
    {
        var path = WritePolicy("ai:\n  enabled: true\n  provider: openai\n  model: gpt-4o\n  allowedProviders: [anthropic]\n");
        try
        {
            var built = 0;
            var plugin = new AICodeReviewPlugin(_ =>
            {
                built++;
                return new CountingClient();
            });
            var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff, PolicyPath = path };

            var findings = plugin.Run(context);

            Assert.Empty(findings);
            Assert.Equal(0, built);
            var record = context.AiAudit.Call!;
            Assert.Equal(AiAuditStatus.Skipped, record.Status);
            Assert.Equal("provider-not-allowed", record.Reason);
            var audit = AiAuditBuilder.Build(PolicyLoader.LoadAIConfig(path), record, 0, 0);
            Assert.Equal(AiAuditStatus.Skipped, audit.Status);
            Assert.Equal("provider-not-allowed", audit.Reason);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Run_ARefusedHost_BuildsNoClient_AndAuditsSkippedWithHostNotAllowed()
    {
        var path = WritePolicy("ai:\n  enabled: true\n  provider: openai-compatible\n  model: acme-review-model\n  baseUrl: https://other.acme-co.example/v1\n  allowedHosts: [models.acme-co.example]\n");
        try
        {
            var built = 0;
            var plugin = new AICodeReviewPlugin(_ =>
            {
                built++;
                return new CountingClient();
            });
            var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff, PolicyPath = path };

            Assert.Empty(plugin.Run(context));

            Assert.Equal(0, built);
            Assert.Equal("host-not-allowed", context.AiAudit.Call!.Reason);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Run_ARefusedModel_AuditsSkippedWithModelNotAllowed()
    {
        var path = WritePolicy("ai:\n  enabled: true\n  provider: openai\n  model: gpt-5-preview\n  allowedModels: [\"gpt-4o*\"]\n");
        try
        {
            var plugin = new AICodeReviewPlugin(_ => new CountingClient());
            var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff, PolicyPath = path };

            Assert.Empty(plugin.Run(context));

            Assert.Equal("model-not-allowed", context.AiAudit.Call!.Reason);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AnAiRefusal_NeverGates_EvenAtTheStrictestThreshold()
    {
        var config = new AIConfig { Enabled = true, Provider = "openai", AllowedProviders = ["anthropic"] };
        var notes = ConfigFindings.FromWarnings(AiClientFactory.GetConfigWarnings(config, NoEnvironment)).ToList();
        var gate = new GateConfig { FailThreshold = Severity.Info, AdvisoryOnly = false };

        var note = Assert.Single(notes);
        Assert.Equal(GateLogic.ConfigurationRule, note.Rule);
        Assert.Equal(Severity.Info, note.Severity);
        Assert.True(GateLogic.Passes(notes, gate));
    }

    // ----- the policy keys -----

    private static AIConfig Load(string yaml)
    {
        var path = WritePolicy(yaml);
        try
        {
            return PolicyLoader.LoadAIConfig(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LoadAIConfig_GovernanceKeysDefaultToNothingRestricted()
    {
        var config = Load("ai:\n  enabled: true\n");

        Assert.Empty(config.AllowedProviders);
        Assert.Empty(config.AllowedModels);
        Assert.Empty(config.Fallback);
        Assert.Null(config.MaxCostPerRun);
        Assert.Empty(new AIConfig().AllowedProviders);
        Assert.Null(new AIConfig().MaxCostPerRun);
    }

    [Fact]
    public void LoadAIConfig_ReadsTheLists_TrimsThem_AndLowerCasesTheProviders()
    {
        var config = Load("""
            ai:
              enabled: true
              allowedProviders: [" Azure-OpenAI ", anthropic, ""]
              allowedModels: [" gpt-4o* ", Claude-Example-Model]
              fallback:
                - provider: " Anthropic "
                  model: " claude-example-model "
                  baseUrl: " https://claude.acme-co.example/anthropic "
                - provider: openai
                  model: gpt-4o-mini
              maxCostPerRun: 0.5
            """);

        Assert.Equal(new[] { "azure-openai", "anthropic" }, config.AllowedProviders.ToArray());
        Assert.Equal(new[] { "gpt-4o*", "Claude-Example-Model" }, config.AllowedModels.ToArray());
        Assert.Equal(2, config.Fallback.Count);
        Assert.Equal(new AiFallbackEntry("anthropic", "claude-example-model", "https://claude.acme-co.example/anthropic"), config.Fallback[0]);
        Assert.Equal(new AiFallbackEntry("openai", "gpt-4o-mini"), config.Fallback[1]);
        Assert.Equal(0.5m, config.MaxCostPerRun);
    }

    [Fact]
    public void LoadAIConfig_AFallbackEntryNeedsAProviderAndAModel_AndAtMostThreeAreRead()
    {
        var path = WritePolicy("""
            ai:
              enabled: true
              fallback:
                - provider: anthropic
                - model: only-a-model
                - just a string
                - { provider: openai, model: one }
                - { provider: openai, model: two }
                - { provider: openai, model: three }
                - { provider: openai, model: four }
            """);
        try
        {
            var config = PolicyLoader.LoadAIConfig(path);
            var warnings = PolicyLoader.GetAIConfigWarnings(path);

            Assert.Equal(new[] { "one", "two", "three" }, config.Fallback.Select(e => e.Model).ToArray());
            Assert.Contains("ai.fallback: 3 entries need a provider and a model; they are ignored", warnings);
            Assert.Contains("ai.fallback: only the first 3 entries are used; 1 ignored", warnings);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("0.25", 0.25)]
    [InlineData("3", 3)]
    public void LoadAIConfig_ReadsTheCap(string text, double expected)
    {
        Assert.Equal((decimal)expected, Load($"ai:\n  maxCostPerRun: {text}\n").MaxCostPerRun!.Value);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("plenty")]
    [InlineData("\"\"")]
    [InlineData("{ amount: 1 }")]
    [InlineData("[1]")]
    public void LoadAIConfig_ANegativeOrNonNumericCap_IsInvalid_AndNeverAnUnlimitedRun(string value)
    {
        var config = Load($"ai:\n  maxCostPerRun: {value}\n");

        Assert.Null(config.MaxCostPerRun);
        Assert.Equal(new[] { "ai.maxCostPerRun" }, config.GovernanceInvalid.ToArray());
        Assert.Equal(AiAuditReasons.GovernanceInvalid, AiGovernance.CheckInvalid(config)?.Reason);
    }

    [Fact]
    public void TheValidator_AcceptsTheGovernanceKeys_AndReportsAWrongType()
    {
        var path = WritePolicy("""
            ai:
              enabled: true
              allowedProviders: [anthropic]
              allowedModels: ["claude-*"]
              fallback:
                - provider: openai
                  model: gpt-4o
                  baseUrl: https://models.acme-co.example/v1
              maxCostPerRun: 0.5
            """);
        var bad = WritePolicy("ai:\n  allowedProviders: anthropic\n  maxCostPerRun: plenty\n");
        try
        {
            Assert.Empty(PolicyValidator.Validate(path));
            var warnings = PolicyValidator.Validate(bad);
            Assert.Contains("ai.allowedProviders: expected a list, found a single value; AI review skipped", warnings);
            Assert.Contains("ai.maxCostPerRun: 'plenty' is not a number; AI review skipped", warnings);
        }
        finally
        {
            File.Delete(path);
            File.Delete(bad);
        }
    }
}
