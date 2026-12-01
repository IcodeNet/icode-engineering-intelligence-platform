using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class PolicyBooleanParsingTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles)
        {
            try { File.Delete(f); } catch { }
        }
    }

    private string WriteTempYaml(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-bool-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData("TRUE")]
    [InlineData("yes")]
    [InlineData("Yes")]
    [InlineData("on")]
    [InlineData("ON")]
    [InlineData("1")]
    [InlineData(" true ")]
    public void ParseBool_TrueSpellings_AreTrue(string value)
    {
        Assert.True(PolicyLoader.ParseBool(value, false, out var recognised));
        Assert.True(recognised);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("False")]
    [InlineData("FALSE")]
    [InlineData("no")]
    [InlineData("No")]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData("0")]
    [InlineData("False ")]
    public void ParseBool_FalseSpellings_AreFalse(string value)
    {
        Assert.False(PolicyLoader.ParseBool(value, true, out var recognised));
        Assert.True(recognised);
    }

    [Theory]
    [InlineData("maybe", true)]
    [InlineData("maybe", false)]
    [InlineData("", true)]
    [InlineData("  ", false)]
    [InlineData("2", true)]
    [InlineData(null, false)]
    public void ParseBool_Unrecognised_ReturnsDefault(string? value, bool defaultValue)
    {
        Assert.Equal(defaultValue, PolicyLoader.ParseBool(value, defaultValue, out var recognised));
        Assert.False(recognised);
    }

    [Theory]
    [InlineData("no", false)]
    [InlineData("off", false)]
    [InlineData("'False '", false)]
    [InlineData("NO", false)]
    [InlineData("yes", true)]
    public void InlineSuppressionsEnabled_AcceptsAllSpellings(string raw, bool expected)
    {
        var path = WriteTempYaml($"inlineSuppressions:\n  enabled: {raw}\n");
        Assert.Equal(expected, PolicyLoader.LoadInlineSuppressionsEnabled(path));
        Assert.Empty(PolicyLoader.GetBooleanWarnings(path));
    }

    [Fact]
    public void InlineSuppressionsEnabled_Unrecognised_KeepsDefaultAndWarns()
    {
        var path = WriteTempYaml("inlineSuppressions:\n  enabled: nope\n");
        Assert.True(PolicyLoader.LoadInlineSuppressionsEnabled(path));
        Assert.Equal("inlineSuppressions.enabled: 'nope' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
    }

    [Theory]
    [InlineData("no", false)]
    [InlineData("off", false)]
    [InlineData("yes", true)]
    [InlineData("on", true)]
    public void GateAdvisoryOnly_AcceptsAllSpellings(string raw, bool expected)
    {
        var path = WriteTempYaml($"gate:\n  advisoryOnly: {raw}\n");
        Assert.Equal(expected, PolicyLoader.LoadGate(path).AdvisoryOnly);
        Assert.Empty(PolicyLoader.GetBooleanWarnings(path));
    }

    [Fact]
    public void GateAdvisoryOnly_Unrecognised_KeepsAdvisoryAndWarns()
    {
        var path = WriteTempYaml("gate:\n  advisoryOnly: fasle\n");
        Assert.True(PolicyLoader.LoadGate(path).AdvisoryOnly);
        Assert.Equal("gate.advisoryOnly: 'fasle' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
    }

    [Fact]
    public void SectionEnabledKeys_AcceptYesAndOn()
    {
        var path = WriteTempYaml("""
            ai:
              enabled: yes
            persistence:
              enabled: on
            crossRepo:
              enabled: Yes
            incidentFeedback:
              enabled: ON
            testExpectation:
              enabled: yes
            businessContext:
              enabled: on
              workItemLinkCheckEnabled: no
              workItemRequireRef: yes
              fetchFullContext: on
            """);
        Assert.True(PolicyLoader.LoadAIConfig(path).Enabled);
        Assert.True(PolicyLoader.LoadPersistenceConfig(path).Enabled);
        Assert.True(PolicyLoader.LoadCrossRepo(path).Enabled);
        Assert.True(PolicyLoader.LoadIncidentFeedback(path).Enabled);
        Assert.True(PolicyLoader.LoadTestExpectation(path).Enabled);
        var bc = PolicyLoader.LoadBusinessContext(path);
        Assert.True(bc.Enabled);
        Assert.False(bc.WorkItemLinkCheckEnabled);
        Assert.True(bc.WorkItemRequireRef);
        Assert.True(bc.FetchFullContext);
        Assert.Empty(PolicyLoader.GetBooleanWarnings(path));
    }

    [Fact]
    public void SectionEnabledKeys_DefaultOnKeys_AcceptNoAndOff()
    {
        var path = WriteTempYaml("""
            secretScan:
              enabled: no
            prRisk:
              enabled: off
              dimensions:
                analyzers:
                  FilesTouched:
                    enabled: No
            """);
        Assert.False(PolicyLoader.LoadSecretScan(path).Enabled);
        Assert.False(PolicyLoader.LoadPrRisk(path).Enabled);
        Assert.False(PolicyLoader.LoadPrRisk(path).DimensionAnalyzersEnabled["FilesTouched"]);
        Assert.Empty(PolicyLoader.GetBooleanWarnings(path));
    }

    [Fact]
    public void PluginKeys_AcceptAllSpellings()
    {
        var path = WriteTempYaml("""
            plugins:
              SecretScan:
                enabled: off
              PrRisk:
                enabled: yes
                advisoryOnly: on
              ArchitectureBoundary:
                advisoryOnly: no
              AICodeReview:
                advisoryOnly: off
            """);
        var config = PolicyLoader.LoadPluginConfig(path);
        Assert.False(config["SecretScan"]);
        Assert.True(config["PrRisk"]);
        var advisory = PolicyLoader.LoadAdvisoryOnlyPluginNames(path);
        Assert.Contains("PrRisk", advisory);
        Assert.DoesNotContain("ArchitectureBoundary", advisory);
        Assert.Contains("AICodeReview", advisory);
        Assert.Equal("AICodeReview", Assert.Single(PolicyLoader.LoadIgnoredAIAdvisoryOverrides(path)));
        Assert.Empty(PolicyLoader.GetBooleanWarnings(path));
    }

    [Fact]
    public void Unrecognised_AcrossKeys_UsesDocumentedDefaultsAndWarnsOncePerKey()
    {
        var path = WriteTempYaml("""
            secretScan:
              enabled: nah
            ai:
              enabled: maybe
            persistence:
              enabled: sure
            businessContext:
              workItemLinkCheckEnabled: dunno
            plugins:
              PrRisk:
                enabled: perhaps
                advisoryOnly: kinda
            """);
        Assert.True(PolicyLoader.LoadSecretScan(path).Enabled);
        Assert.False(PolicyLoader.LoadAIConfig(path).Enabled);
        Assert.False(PolicyLoader.LoadPersistenceConfig(path).Enabled);
        Assert.True(PolicyLoader.LoadBusinessContext(path).WorkItemLinkCheckEnabled);
        Assert.True(PolicyLoader.LoadPluginConfig(path)["PrRisk"]);
        Assert.DoesNotContain("PrRisk", PolicyLoader.LoadAdvisoryOnlyPluginNames(path));

        var warnings = PolicyLoader.GetBooleanWarnings(path);
        Assert.Equal(6, warnings.Count);
        Assert.Contains("secretScan.enabled: 'nah' is not a boolean; using true", warnings);
        Assert.Contains("ai.enabled: 'maybe' is not a boolean; using false", warnings);
        Assert.Contains("persistence.enabled: 'sure' is not a boolean; using false", warnings);
        Assert.Contains("businessContext.workItemLinkCheckEnabled: 'dunno' is not a boolean; using true", warnings);
        Assert.Contains("plugins.PrRisk.enabled: 'perhaps' is not a boolean; using true", warnings);
        Assert.Contains("plugins.PrRisk.advisoryOnly: 'kinda' is not a boolean; using false", warnings);
    }

    [Fact]
    public void GetBooleanWarnings_MissingFileOrKeys_NoWarnings()
    {
        Assert.Empty(PolicyLoader.GetBooleanWarnings("/nonexistent/policy.yml"));
        Assert.Empty(PolicyLoader.GetBooleanWarnings(WriteTempYaml("gate:\n  failThreshold: Major\ninlineSuppressions: {}\n")));
    }
}
