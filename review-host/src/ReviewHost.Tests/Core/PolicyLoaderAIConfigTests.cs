using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class PolicyLoaderAIConfigTests
{
    [Fact]
    public void LoadAIConfig_NoFile_ReturnsDefaults()
    {
        var config = PolicyLoader.LoadAIConfig("/nonexistent/policy.yml");

        Assert.False(config.Enabled);
        Assert.Equal("gpt-4o", config.Deployment);
        Assert.Equal(4096, config.MaxTokens);
        Assert.Equal(0.10m, config.CostBudgetPerRun);
        Assert.Equal("v1", config.PromptVersion);
    }

    [Fact]
    public void LoadAIConfig_Enabled_ParsesAllFields()
    {
        var yaml = """
            schemaVersion: "1.0"
            gate:
              advisoryOnly: true
            ai:
              enabled: true
              deployment: gpt-4.1
              maxTokens: 8192
              costBudgetPerRun: 0.25
              promptVersion: v2
            """;
        var path = WriteTempPolicy(yaml);
        try
        {
            var config = PolicyLoader.LoadAIConfig(path);

            Assert.True(config.Enabled);
            Assert.Equal("gpt-4.1", config.Deployment);
            Assert.Equal(8192, config.MaxTokens);
            Assert.Equal(0.25m, config.CostBudgetPerRun);
            Assert.Equal("v2", config.PromptVersion);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadAIConfig_NoSection_ReturnsDefaults()
    {
        var yaml = """
            schemaVersion: "1.0"
            gate:
              advisoryOnly: true
            """;
        var path = WriteTempPolicy(yaml);
        try
        {
            var config = PolicyLoader.LoadAIConfig(path);
            Assert.False(config.Enabled);
            Assert.Equal("gpt-4o", config.Deployment);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadAIConfig_SystemPrompt_ParsesOverride()
    {
        var yaml = """
            schemaVersion: "1.0"
            gate:
              advisoryOnly: true
            ai:
              enabled: true
              systemPrompt: |
                You are a React/TypeScript specialist. Focus on hooks and component patterns.
            """;
        var path = WriteTempPolicy(yaml);
        try
        {
            var config = PolicyLoader.LoadAIConfig(path);
            Assert.NotNull(config.SystemPrompt);
            Assert.Contains("React/TypeScript", config.SystemPrompt);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadAIConfig_SystemPromptOverrides_ParsesMap()
    {
        var yaml = """
            schemaVersion: "1.0"
            gate:
              advisoryOnly: true
            ai:
              enabled: true
              systemPromptOverrides:
                "apps/web": "Review as React/TS frontend."
                "orders-api/": "Review as .NET C# backend."
            """;
        var path = WriteTempPolicy(yaml);
        try
        {
            var config = PolicyLoader.LoadAIConfig(path);
            Assert.Equal(2, config.SystemPromptOverrides.Count);
            Assert.True(config.SystemPromptOverrides.ContainsKey("apps/web"));
            Assert.Equal("Review as React/TS frontend.", config.SystemPromptOverrides["apps/web"]);
            Assert.True(config.SystemPromptOverrides.ContainsKey("orders-api/"));
            Assert.Equal("Review as .NET C# backend.", config.SystemPromptOverrides["orders-api/"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadPersistenceConfig_NoFile_ReturnsDefaults()
    {
        var config = PolicyLoader.LoadPersistenceConfig("/nonexistent/policy.yml");
        Assert.False(config.Enabled);
        Assert.Equal("eip-findings", config.ContainerName);
    }

    [Fact]
    public void LoadPersistenceConfig_Enabled_ParsesFields()
    {
        var yaml = """
            schemaVersion: "1.0"
            gate:
              advisoryOnly: true
            persistence:
              enabled: true
              containerName: my-custom-container
            """;
        var path = WriteTempPolicy(yaml);
        try
        {
            var config = PolicyLoader.LoadPersistenceConfig(path);
            Assert.True(config.Enabled);
            Assert.Equal("my-custom-container", config.ContainerName);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void ShouldPersist_RequiresPolicyEnabledAndConnectionString(bool enabled, bool connectionStringPresent, bool expected)
    {
        var config = new PersistenceConfig { Enabled = enabled };
        Assert.Equal(expected, BlobPersistenceService.ShouldPersist(config, connectionStringPresent));
    }

    [Fact]
    public void ShouldPersist_NoPersistenceSection_DoesNotPersistEvenWithConnectionString()
    {
        var path = WriteTempPolicy("schemaVersion: \"1.0\"\ngate:\n  advisoryOnly: true\n");
        try
        {
            var config = PolicyLoader.LoadPersistenceConfig(path);
            Assert.False(BlobPersistenceService.ShouldPersist(config, connectionStringPresent: true));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_AICodeReview_DefaultsToAdvisoryOnly()
    {
        var yaml = """
            schemaVersion: "1.0"
            gate:
              advisoryOnly: true
            plugins:
              AICodeReview:
                enabled: true
            """;
        var path = WriteTempPolicy(yaml);
        try
        {
            var names = PolicyLoader.LoadAdvisoryOnlyPluginNames(path);
            Assert.Contains("AICodeReview", names);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_AICodeReview_ExplicitFalse_StillAdvisoryOnly()
    {
        var yaml = """
            plugins:
              AICodeReview:
                enabled: true
                advisoryOnly: false
            """;
        var path = WriteTempPolicy(yaml);
        try
        {
            Assert.Contains("AICodeReview", PolicyLoader.LoadAdvisoryOnlyPluginNames(path));
            Assert.Equal(new[] { "AICodeReview" }, PolicyLoader.LoadIgnoredAIAdvisoryOverrides(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadIgnoredAIAdvisoryOverrides_IgnoresDeterministicPluginsAndTrueValues()
    {
        var yaml = """
            plugins:
              SecretScan:
                advisoryOnly: false
              AICodeReview:
                advisoryOnly: true
            """;
        var path = WriteTempPolicy(yaml);
        try { Assert.Empty(PolicyLoader.LoadIgnoredAIAdvisoryOverrides(path)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AIPluginNames_CoverEveryIAIReviewPluginInTheHostAssemblies()
    {
        // Anchor types force every host assembly to be loaded before scanning.
        var anchors = new[]
        {
            typeof(IAIReviewPlugin).Assembly,
            typeof(GateLogic).Assembly,
            typeof(ReviewHost.Plugins.SecretScanPlugin).Assembly,
            typeof(ReviewHost.Plugins.AICodeReviewPlugin).Assembly
        };
        var assemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Concat(anchors)
            .Where(a => a.GetName().Name?.StartsWith("ReviewHost.", StringComparison.Ordinal) == true && !a.GetName().Name!.EndsWith(".Tests", StringComparison.Ordinal))
            .Distinct()
            .ToList();

        var aiTypes = assemblies.SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAIReviewPlugin).IsAssignableFrom(t))
            .ToList();
        Assert.NotEmpty(aiTypes);
        foreach (var t in aiTypes)
        {
            Assert.True(t.GetConstructor(Type.EmptyTypes) != null,
                $"{t.FullName} implements IAIReviewPlugin but has no public parameterless constructor, so its name cannot be checked against AIPluginNames.All. Add one or extend this test.");
            var plugin = (IAIReviewPlugin)Activator.CreateInstance(t)!;
            Assert.True(AIPluginNames.IsAIPlugin(plugin.Name), $"{t.Name} ({plugin.Name}) is missing from AIPluginNames.All");
        }
    }

    [Fact]
    public void LoadAIConfig_Defaults_HaveNoThresholdAndNoRates()
    {
        var config = PolicyLoader.LoadAIConfig("/nonexistent/policy.yml");

        Assert.Equal(0, config.MinConfidence);
        Assert.Null(config.CostPerMillionInputTokens);
        Assert.Null(config.CostPerMillionOutputTokens);
        Assert.Equal("USD", config.CostCurrency);
    }

    [Fact]
    public void LoadAIConfig_ReadsMinConfidenceRatesAndCurrency()
    {
        var path = WriteTempPolicy("ai:\n  enabled: true\n  minConfidence: 0.75\n  costPerMillionInputTokens: 2.5\n  costPerMillionOutputTokens: 10\n  costCurrency: gbp\n");
        try
        {
            var config = PolicyLoader.LoadAIConfig(path);

            Assert.Equal(0.75, config.MinConfidence);
            Assert.Equal(2.5m, config.CostPerMillionInputTokens);
            Assert.Equal(10m, config.CostPerMillionOutputTokens);
            Assert.Equal("GBP", config.CostCurrency);
            Assert.Empty(PolicyLoader.GetAIConfigWarnings(path));
            Assert.DoesNotContain(PolicyValidator.Validate(path), w => w.Contains("unknown key", StringComparison.Ordinal));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("1.5", 1.0, "ai.minConfidence: '1.5' is outside 0 to 1; using 1")]
    [InlineData("-0.2", 0.0, "ai.minConfidence: '-0.2' is outside 0 to 1; using 0")]
    public void LoadAIConfig_MinConfidenceOutsideZeroToOne_IsLimitedAndReported(string value, double expected, string warning)
    {
        var path = WriteTempPolicy($"ai:\n  enabled: true\n  minConfidence: {value}\n");
        try
        {
            Assert.Equal(expected, PolicyLoader.LoadAIConfig(path).MinConfidence);
            Assert.Equal(new[] { warning }, PolicyLoader.GetAIConfigWarnings(path).ToArray());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadAIConfig_NegativeRate_IsIgnoredAndReported()
    {
        var path = WriteTempPolicy("ai:\n  enabled: true\n  costPerMillionInputTokens: -1\n  costPerMillionOutputTokens: 10\n");
        try
        {
            var config = PolicyLoader.LoadAIConfig(path);
            Assert.Null(config.CostPerMillionInputTokens);
            Assert.Equal(10m, config.CostPerMillionOutputTokens);
            Assert.Contains("ai.costPerMillionInputTokens: '-1' is negative; ignored", PolicyLoader.GetAIConfigWarnings(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void GetAIConfigWarnings_OneRateWithoutTheOther_SaysNoCostIsRecorded()
    {
        var path = WriteTempPolicy("ai:\n  enabled: true\n  costPerMillionInputTokens: 2.5\n");
        try
        {
            var warning = Assert.Single(PolicyLoader.GetAIConfigWarnings(path));
            Assert.Contains("set both costPerMillionInputTokens and costPerMillionOutputTokens", warning);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadAIConfig_PathNotes_ReadsEntriesInOrder_AndReportsIncompleteOnes()
    {
        var yaml = """
            ai:
              enabled: true
              pathNotes:
                - path: "src/api/**"
                  note: "Check input validation and auth on every endpoint."
                - path: "src/web/**"
                - note: "No path."
                - path: ["src/**"]
                  note: "A list is not a path."
                - path: " **/*.sql "
                  note: " Check for string-built queries. "
            """;
        var path = WriteTempPolicy(yaml);
        try
        {
            var config = PolicyLoader.LoadAIConfig(path);
            Assert.Equal(
                [new AiPathNote("src/api/**", "Check input validation and auth on every endpoint."), new AiPathNote("**/*.sql", "Check for string-built queries.")],
                config.PathNotes);
            var warning = Assert.Single(PolicyLoader.GetAIConfigWarnings(path));
            Assert.Equal("ai.pathNotes: 3 entries need a path and a note; they are ignored", warning);
            Assert.DoesNotContain(PolicyValidator.Validate(path), w => w.Contains("unknown key", StringComparison.Ordinal));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadAIConfig_NoPathNotes_IsEmpty()
    {
        var path = WriteTempPolicy("ai:\n  enabled: true\n");
        try
        {
            Assert.Empty(PolicyLoader.LoadAIConfig(path).PathNotes);
        }
        finally { File.Delete(path); }
    }

    private static string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-test-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }
}
