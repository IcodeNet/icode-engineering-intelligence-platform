using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>
/// A governance key (<c>ai.allowedProviders</c>, <c>ai.allowedModels</c>, <c>ai.allowedHosts</c>, <c>ai.maxCostPerRun</c>) that is set to a value that cannot be read fails closed: the run makes no call,
/// the audit says <c>governance-invalid</c> and an Info note names the key. An absent or null key is unset and an empty list restricts nothing. A stub client stands in for the model.
/// </summary>
public class AiGovernanceInvalidTests
{
    private const string Diff = "+++ b/src/a.cs\n+var x = 1;\n";

    private static readonly string[] ListKeys = ["allowedProviders", "allowedModels", "allowedHosts"];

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

    private static string WritePolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-test-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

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

    /// <summary>Every list key with every value that is not a usable list.</summary>
    public static TheoryData<string, string> MalformedLists()
    {
        var data = new TheoryData<string, string>();
        foreach (var key in ListKeys)
        {
            data.Add(key, "anthropic");
            data.Add(key, "7");
            data.Add(key, "true");
            data.Add(key, "{ host: gateway.acme-co.example }");
            data.Add(key, "[\"\", \"  \"]");
            data.Add(key, "[~]");
            data.Add(key, "[[anthropic]]");
            data.Add(key, "[{ name: anthropic }]");
            data.Add(key, "[anthropic, { name: openai }]");
        }

        return data;
    }

    // ----- the policy reading -----

    [Theory]
    [MemberData(nameof(MalformedLists))]
    public void LoadAIConfig_AMalformedList_IsInvalid_AndReadsAsEmpty(string key, string value)
    {
        var config = Load($"ai:\n  enabled: true\n  {key}: {value}\n");

        Assert.Equal(new[] { $"ai.{key}" }, config.GovernanceInvalid.ToArray());
        Assert.Empty(config.AllowedProviders);
        Assert.Empty(config.AllowedModels);
        Assert.Empty(config.AllowedHosts);
        Assert.Equal(AiAuditReasons.GovernanceInvalid, AiGovernance.CheckInvalid(config)?.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  allowedProviders: ~\n")]
    [InlineData("  allowedProviders: null\n")]
    [InlineData("  allowedProviders: []\n")]
    [InlineData("  allowedModels: [anthropic, \"\"]\n")]
    [InlineData("  allowedHosts: [\"gateway.acme-co.example\"]\n  maxCostPerRun: 0\n")]
    [InlineData("  maxCostPerRun: ~\n")]
    [InlineData("  maxCostPerRun: 0.25\n")]
    public void LoadAIConfig_AbsentNullAndEmptyKeys_AreNotInvalid(string lines)
    {
        var config = Load($"ai:\n  enabled: true\n{lines}");

        Assert.Empty(config.GovernanceInvalid);
        Assert.Null(AiGovernance.CheckInvalid(config));
    }

    [Fact]
    public void LoadAIConfig_EveryInvalidKeyIsListedOnce_ByName()
    {
        var config = Load("ai:\n  enabled: true\n  allowedProviders: anthropic\n  allowedModels: 7\n  allowedHosts: { a: b }\n  maxCostPerRun: plenty\n");

        Assert.Equal(
            new[] { "ai.allowedHosts", "ai.allowedProviders", "ai.allowedModels", "ai.maxCostPerRun" },
            config.GovernanceInvalid.ToArray());
    }

    // ----- the notes -----

    [Theory]
    [MemberData(nameof(MalformedLists))]
    public void GetConfigWarnings_AMalformedList_IsOneNoteThatNamesTheKeyOnly(string key, string value)
    {
        var config = Load($"ai:\n  enabled: true\n  provider: openai\n  {key}: {value}\n");

        var note = Assert.Single(AiClientFactory.GetConfigWarnings(config, _ => "test-value"));

        Assert.Equal($"ai.{key}: expected a list of names; AI review skipped.", note);
    }

    [Fact]
    public void GetConfigWarnings_ABadCap_IsOneNoteThatNamesTheKeyOnly_AndNoNoteEchoesTheValue()
    {
        var config = Load("ai:\n  enabled: true\n  provider: openai\n  maxCostPerRun: secret-looking-value\n");

        var note = Assert.Single(AiClientFactory.GetConfigWarnings(config, _ => "test-value"));

        Assert.Equal("ai.maxCostPerRun: expected a number of at least 0; AI review skipped.", note);
        Assert.DoesNotContain("secret-looking", note);
    }

    [Fact]
    public void GetConfigWarnings_SeveralBadKeys_AreOneNoteEach_AndNothingElse()
    {
        var config = Load("""
            ai:
              enabled: true
              provider: openai
              allowedProviders: anthropic
              maxCostPerRun: -3
              fallback:
                - provider: anthropic
                  model: claude-example-model
            """);

        // The environment has no key at all, yet only the unreadable keys are reported: the run is refused before anything else matters.
        var notes = AiClientFactory.GetConfigWarnings(config, _ => null);

        Assert.Equal(
            new[]
            {
                "ai.allowedProviders: expected a list of names; AI review skipped.",
                "ai.maxCostPerRun: expected a number of at least 0; AI review skipped."
            },
            notes.ToArray());
    }

    [Fact]
    public void AnUnreadableKey_IsAnInfoNote_AndNeverGates_EvenAtTheStrictestThreshold()
    {
        var config = Load("ai:\n  enabled: true\n  provider: openai\n  allowedProviders: anthropic\n");
        var notes = ConfigFindings.FromWarnings(AiClientFactory.GetConfigWarnings(config, _ => "test-value")).ToList();
        var gate = new GateConfig { FailThreshold = Severity.Info, AdvisoryOnly = false };

        var note = Assert.Single(notes);
        Assert.Equal(GateLogic.ConfigurationRule, note.Rule);
        Assert.Equal(Severity.Info, note.Severity);
        Assert.True(GateLogic.Passes(notes, gate));
    }

    // ----- the run -----

    [Theory]
    [MemberData(nameof(MalformedLists))]
    public void Run_AMalformedList_BuildsNoClient_MakesNoCall_AndAuditsGovernanceInvalid(string key, string value)
    {
        AssertRefusedFromPolicy($"ai:\n  enabled: true\n  provider: openai\n  model: gpt-4o\n  {key}: {value}\n");
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("plenty")]
    [InlineData("{ amount: 1 }")]
    public void Run_ABadCap_BuildsNoClient_MakesNoCall_AndAuditsGovernanceInvalid(string value)
    {
        AssertRefusedFromPolicy($"ai:\n  enabled: true\n  provider: openai\n  model: gpt-4o\n  costPerMillionInputTokens: 1\n  costPerMillionOutputTokens: 1\n  maxCostPerRun: {value}\n");
    }

    [Fact]
    public void Run_AMalformedKey_OnAConfigWithFallback_BuildsNoClientAtAll_AndRecordsNoChain()
    {
        var path = WritePolicy("""
            ai:
              enabled: true
              provider: openai
              model: gpt-4o
              allowedModels: gpt-4o
              fallback:
                - provider: anthropic
                  model: claude-example-model
            """);
        try
        {
            var built = 0;
            var stub = new CountingClient();
            var plugin = new AICodeReviewPlugin(_ =>
            {
                built++;
                return stub;
            });
            var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff, PolicyPath = path };

            Assert.Empty(plugin.Run(context));

            Assert.Equal(0, built);
            Assert.Equal(0, stub.Calls);
            var record = Assert.IsType<AiCallRecord>(context.AiAudit.Call);
            Assert.Equal(AiAuditStatus.Skipped, record.Status);
            Assert.Equal("governance-invalid", record.Reason);
            Assert.Null(record.Chain);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Review_AnInvalidKeyOnTheConfig_MakesNoCall()
    {
        var stub = new CountingClient();
        var config = new AIConfig { Enabled = true, Provider = "openai", GovernanceInvalid = ["ai.allowedHosts"] };
        var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff };

        Assert.Empty(new AICodeReviewPlugin(_ => stub).Review(context, config, "gpt-4o", [], stub));

        Assert.Equal(0, stub.Calls);
        Assert.Equal("governance-invalid", context.AiAudit.Call!.Reason);
    }

    [Fact]
    public void Run_AnEmptyList_RestrictsNothing_AndTheCallIsMade()
    {
        var path = WritePolicy("ai:\n  enabled: true\n  provider: openai\n  model: gpt-4o\n  allowedProviders: []\n  allowedModels: []\n  allowedHosts: []\n");
        try
        {
            var stub = new CountingClient();
            var plugin = new AICodeReviewPlugin(_ => stub);
            var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff, PolicyPath = path };

            plugin.Run(context);

            Assert.Equal(1, stub.Calls);
            Assert.Equal(AiAuditStatus.Completed, context.AiAudit.Call!.Status);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Run_ADisabledAi_IgnoresAnUnreadableKey_BecauseNothingIsCalled()
    {
        var path = WritePolicy("ai:\n  enabled: false\n  allowedProviders: anthropic\n");
        try
        {
            var plugin = new AICodeReviewPlugin(_ => new CountingClient());
            var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff, PolicyPath = path };

            Assert.Empty(plugin.Run(context));

            Assert.Null(context.AiAudit.Call);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ----- the validator -----

    [Fact]
    public void TheValidator_SaysThatAnUnreadableGovernanceKeySkipsTheReview_AndKeepsTheDefaultWordingElsewhere()
    {
        var path = WritePolicy("""
            ai:
              allowedProviders: anthropic
              allowedModels: [[a]]
              allowedHosts:
                host: gateway.acme-co.example
              maxCostPerRun: plenty
              timeoutSeconds: soon
            """);
        try
        {
            var warnings = PolicyValidator.Validate(path);

            Assert.Contains("ai.allowedProviders: expected a list, found a single value; AI review skipped", warnings);
            Assert.Contains("ai.allowedModels[0]: expected a string, found a list; AI review skipped", warnings);
            Assert.Contains("ai.allowedHosts: expected a list, found a map; AI review skipped", warnings);
            Assert.Contains("ai.maxCostPerRun: 'plenty' is not a number; AI review skipped", warnings);
            Assert.Contains("ai.timeoutSeconds: 'soon' is not a whole number; using the default", warnings);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void AssertRefusedFromPolicy(string yaml)
    {
        var path = WritePolicy(yaml);
        try
        {
            var built = 0;
            var stub = new CountingClient();
            var plugin = new AICodeReviewPlugin(_ =>
            {
                built++;
                return stub;
            });
            var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = Diff, PolicyPath = path };

            Assert.Empty(plugin.Run(context));

            Assert.Equal(0, built);
            Assert.Equal(0, stub.Calls);
            var record = Assert.IsType<AiCallRecord>(context.AiAudit.Call);
            Assert.Equal(AiAuditStatus.Skipped, record.Status);
            Assert.Equal("governance-invalid", record.Reason);
            var audit = AiAuditBuilder.Build(PolicyLoader.LoadAIConfig(path), record, 0, 0);
            Assert.Equal(AiAuditStatus.Skipped, audit.Status);
            Assert.Equal("governance-invalid", audit.Reason);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
