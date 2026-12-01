using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>The <c>ai.provider</c>, <c>ai.model</c>, <c>ai.baseUrl</c>, <c>ai.allowPrivateNetwork</c> and <c>ai.timeoutSeconds</c> policy keys.</summary>
public class PolicyLoaderAiProviderTests
{
    private static string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-test-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    private static AIConfig Load(string yaml)
    {
        var path = WriteTempPolicy(yaml);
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
    public void Defaults_AreAzureOpenAi_NoBaseUrl_PrivateNetworkOff_AndSixtySeconds()
    {
        var config = new AIConfig();

        Assert.Equal("azure-openai", config.Provider);
        Assert.Null(config.BaseUrl);
        Assert.False(config.AllowPrivateNetwork);
        Assert.Equal(60, config.TimeoutSeconds);
        Assert.Equal("gpt-4o", config.Model);

        var loaded = Load("""
            schemaVersion: "1.0"
            ai:
              enabled: true
            """);
        Assert.Equal("azure-openai", loaded.Provider);
        Assert.Null(loaded.BaseUrl);
        Assert.False(loaded.AllowPrivateNetwork);
        Assert.Equal(60, loaded.TimeoutSeconds);
        Assert.Equal("gpt-4o", loaded.Model);
    }

    [Fact]
    public void LoadAIConfig_ReadsTheProviderKeys()
    {
        var config = Load("""
            schemaVersion: "1.0"
            ai:
              enabled: true
              provider: Azure-OpenAI
              model: gpt-4.1
              baseUrl: " https://gateway.acme-co.example/azure "
              allowPrivateNetwork: true
              timeoutSeconds: 25
            """);

        Assert.Equal("azure-openai", config.Provider);
        Assert.Equal("gpt-4.1", config.Model);
        Assert.Equal("gpt-4.1", config.Deployment);
        Assert.Equal("https://gateway.acme-co.example/azure", config.BaseUrl);
        Assert.True(config.AllowPrivateNetwork);
        Assert.Equal(25, config.TimeoutSeconds);
    }

    [Fact]
    public void LoadAIConfig_ModelIsAnAliasOfDeployment_AndModelWinsWhenBothAreSet()
    {
        var deploymentOnly = Load("""
            ai:
              deployment: acme-deployment
            """);
        var modelOnly = Load("""
            ai:
              model: acme-model
            """);
        var both = Load("""
            ai:
              model: acme-model
              deployment: acme-deployment
            """);

        Assert.Equal("acme-deployment", deploymentOnly.Model);
        Assert.Equal("acme-model", modelOnly.Model);
        Assert.Equal("acme-model", both.Model);
    }

    [Fact]
    public void LoadAIConfig_ABlankProviderOrBaseUrl_FallsBackToTheDefaults()
    {
        var config = Load("""
            ai:
              provider: "  "
              baseUrl: ""
            """);

        Assert.Equal("azure-openai", config.Provider);
        Assert.Null(config.BaseUrl);
    }

    [Theory]
    [InlineData("0", 60)]
    [InlineData("-5", 60)]
    [InlineData("soon", 60)]
    [InlineData("1", 1)]
    [InlineData("120", 120)]
    [InlineData("600", 600)]
    [InlineData("9999", 600)]
    public void LoadAIConfig_TimeoutSeconds_IsLimitedToOneToSixHundred_AndDefaultsToSixty(string value, int expected)
    {
        var config = Load($"""
            ai:
              timeoutSeconds: {value}
            """);

        Assert.Equal(expected, config.TimeoutSeconds);
    }

    [Theory]
    [InlineData("0", "ai.timeoutSeconds: 0 is outside 1 to 600; using 60")]
    [InlineData("-5", "ai.timeoutSeconds: -5 is outside 1 to 600; using 60")]
    [InlineData("601", "ai.timeoutSeconds: 601 is outside 1 to 600; using 600")]
    [InlineData("9999", "ai.timeoutSeconds: 9999 is outside 1 to 600; using 600")]
    public void GetAIConfigWarnings_ATimeoutOutsideOneToSixHundred_IsAnInfoNote_NotASilentLimit(string value, string expected)
    {
        var path = WriteTempPolicy($"""
            ai:
              enabled: true
              timeoutSeconds: {value}
            """);
        try
        {
            var warning = Assert.Single(PolicyLoader.GetAIConfigWarnings(path));
            Assert.Equal(expected, warning);

            var finding = Assert.Single(ConfigFindings.FromWarnings([warning]));
            Assert.Equal(GateLogic.ConfigurationRule, finding.Rule);
            Assert.Equal(Severity.Info, finding.Severity);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("1")]
    [InlineData("60")]
    [InlineData("600")]
    public void GetAIConfigWarnings_ATimeoutInRange_AddsNoNote(string value)
    {
        var path = WriteTempPolicy($"""
            ai:
              timeoutSeconds: {value}
            """);
        try
        {
            Assert.Empty(PolicyLoader.GetAIConfigWarnings(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SchemaFile_LimitsTimeoutSecondsToOneToSixHundred()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "policy", "policy.schema.json");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var timeout = doc.RootElement.GetProperty("properties").GetProperty("ai").GetProperty("properties").GetProperty("timeoutSeconds");

        Assert.Equal("integer", timeout.GetProperty("type").GetString());
        Assert.Equal(1, timeout.GetProperty("minimum").GetInt32());
        Assert.Equal(600, timeout.GetProperty("maximum").GetInt32());
    }

    [Fact]
    public void Validator_AcceptsTheNewKeys_AndReportsAWrongType()
    {
        var good = WriteTempPolicy("""
            schemaVersion: "1.0"
            ai:
              enabled: true
              provider: azure-openai
              model: gpt-4o
              baseUrl: https://gateway.acme-co.example/azure
              allowPrivateNetwork: false
              timeoutSeconds: 30
            """);
        var bad = WriteTempPolicy("""
            schemaVersion: "1.0"
            ai:
              timeoutSeconds: soon
            """);
        try
        {
            Assert.DoesNotContain(PolicyValidator.Validate(good), w => w.StartsWith("ai.", StringComparison.Ordinal));
            Assert.Contains("ai.timeoutSeconds: 'soon' is not a whole number; using the default", PolicyValidator.Validate(bad));
        }
        finally
        {
            File.Delete(good);
            File.Delete(bad);
        }
    }

    [Fact]
    public void BooleanWarnings_CoverAllowPrivateNetwork()
    {
        var path = WriteTempPolicy("""
            ai:
              allowPrivateNetwork: perhaps
            """);
        try
        {
            var warning = Assert.Single(PolicyLoader.GetBooleanWarnings(path));
            Assert.Equal("ai.allowPrivateNetwork: 'perhaps' is not a boolean; using false", warning);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AllowedHostsAndResponseFormat_DefaultToNoHostsAndJsonObject()
    {
        var config = new AIConfig();
        var loaded = Load("""
            schemaVersion: "1.0"
            ai:
              enabled: true
            """);

        Assert.Empty(config.AllowedHosts);
        Assert.Equal("json-object", config.ResponseFormat);
        Assert.Empty(loaded.AllowedHosts);
        Assert.Equal("json-object", loaded.ResponseFormat);
    }

    [Fact]
    public void LoadAIConfig_ReadsAllowedHostsAndResponseFormat()
    {
        var config = Load("""
            schemaVersion: "1.0"
            ai:
              enabled: true
              provider: openai-compatible
              baseUrl: https://gateway.acme-co.example/v1
              allowedHosts:
                - gateway.acme-co.example
                - "  models.acme-co.example  "
                - ""
              responseFormat: JSON-Schema
            """);

        Assert.Equal("openai-compatible", config.Provider);
        Assert.Equal(new[] { "gateway.acme-co.example", "models.acme-co.example" }, config.AllowedHosts.ToArray());
        Assert.Equal("json-schema", config.ResponseFormat);
    }

    [Fact]
    public void LoadAIConfig_AnUnknownResponseFormat_IsJsonObject_WithOneNote()
    {
        var path = WriteTempPolicy("""
            ai:
              enabled: true
              responseFormat: yaml
            """);
        try
        {
            Assert.Equal("json-object", PolicyLoader.LoadAIConfig(path).ResponseFormat);
            var warning = Assert.Single(PolicyLoader.GetAIConfigWarnings(path));
            Assert.StartsWith("ai.responseFormat:", warning);
            Assert.EndsWith("using json-object", warning);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("json-schema")]
    [InlineData("json-object")]
    [InlineData("none")]
    [InlineData("  None ")]
    public void GetAIConfigWarnings_AKnownResponseFormat_HasNoWarning(string value)
    {
        var path = WriteTempPolicy($"ai:\n  responseFormat: \"{value}\"\n");
        try
        {
            Assert.Empty(PolicyLoader.GetAIConfigWarnings(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Validator_KnowsTheNewKeys_AndTypesTheAllowedHostsAsAList()
    {
        var good = WriteTempPolicy("ai:\n  allowedHosts: [gateway.acme-co.example]\n  responseFormat: json-object\n");
        var bad = WriteTempPolicy("ai:\n  allowedHosts:\n    host: gateway.acme-co.example\n");
        try
        {
            Assert.Empty(PolicyValidator.Validate(good));
            Assert.Contains("ai.allowedHosts: expected a list, found a map; using the default", PolicyValidator.Validate(bad));
        }
        finally
        {
            File.Delete(good);
            File.Delete(bad);
        }
    }
}
