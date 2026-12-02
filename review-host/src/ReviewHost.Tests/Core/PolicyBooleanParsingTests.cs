using ReviewHost.Contracts;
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
    public void InlineSuppressionsEnabled_Unrecognised_IsFalseAndWarns()
    {
        var path = WriteTempYaml("inlineSuppressions:\n  enabled: nope\n");
        Assert.False(PolicyLoader.LoadInlineSuppressionsEnabled(path));
        Assert.Equal("inlineSuppressions.enabled: 'nope' is not a boolean; using false", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
    }

    [Theory]
    [InlineData("secretScan:\n  enabled: { a: 1 }\n")]
    [InlineData("secretScan:\n  enabled: [true]\n")]
    public void BooleanKeyWithAContainer_HasNoBooleanWarning_SoThePolicyValidatorReportsItOnce(string yaml)
    {
        var path = WriteTempYaml(yaml);
        Assert.Empty(PolicyLoader.GetBooleanWarnings(path));
        var warning = Assert.Single(PolicyValidator.Validate(path));
        Assert.StartsWith("secretScan.enabled: expected a boolean, found a ", warning);
    }

    [Fact]
    public void InlineSuppressionsEnabled_MissingKey_IsTrue()
    {
        Assert.True(PolicyLoader.LoadInlineSuppressionsEnabled(WriteTempYaml("inlineSuppressions: {}\n")));
    }

    [Fact]
    public void PluginEnabled_Unrecognised_StaysEnabledAndWarns()
    {
        var path = WriteTempYaml("plugins:\n  PrRisk:\n    enabled: perhaps\n");
        Assert.True(PolicyLoader.LoadPluginConfig(path)["PrRisk"]);
        Assert.Equal("plugins.PrRisk.enabled: 'perhaps' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
    }

    [Fact]
    public void SanitiseForMessage_TruncatesAndReplacesControlCharacters()
    {
        Assert.Equal("", PolicyLoader.SanitiseForMessage(null));
        Assert.Equal("short", PolicyLoader.SanitiseForMessage("short"));
        Assert.Equal("a?b??c?d", PolicyLoader.SanitiseForMessage("a\nb\r\nc\td"));
        Assert.Equal(new string('x', 40), PolicyLoader.SanitiseForMessage(new string('x', 40)));
        Assert.Equal(new string('x', 40) + "...", PolicyLoader.SanitiseForMessage(new string('x', 41)));
        Assert.DoesNotContain('\u001b', PolicyLoader.SanitiseForMessage("\u001b[31mred"));
    }

    [Fact]
    public void Warning_EchoesSanitisedValue()
    {
        var long_ = new string('z', 100);
        var path = WriteTempYaml($"secretScan:\n  enabled: \"{long_}\\nINJECTED\"\n");
        var warning = Assert.Single(PolicyLoader.GetBooleanWarnings(path));
        Assert.DoesNotContain('\n', warning);
        Assert.DoesNotContain("INJECTED", warning);
        Assert.Equal($"secretScan.enabled: '{new string('z', 40)}...' is not a boolean; using true", warning);
    }

    [Fact]
    public void Warning_SanitisesPluginName()
    {
        var path = WriteTempYaml("plugins:\n  \"Evil\\nName\":\n    enabled: maybe\n");
        var warning = Assert.Single(PolicyLoader.GetBooleanWarnings(path));
        Assert.DoesNotContain('\n', warning);
        Assert.Contains("plugins.Evil?Name.enabled", warning);
    }

    [Fact]
    public void UnrecognisedValues_BecomeEipConfigFindings()
    {
        var path = WriteTempYaml("secretScan:\n  enabled: nah\ninlineSuppressions:\n  enabled: nope\n");
        var findings = ConfigFindings.FromWarnings(PolicyLoader.GetBooleanWarnings(path)).ToList();
        Assert.Equal(2, findings.Count);
        Assert.All(findings, f =>
        {
            Assert.Equal(GateLogic.ConfigurationRule, f.Rule);
            Assert.Equal(Severity.Info, f.Severity);
            Assert.Contains("is not a boolean", f.Message);
        });
        Assert.Contains(findings, f => f.Message == "inlineSuppressions.enabled: 'nope' is not a boolean; using false");
    }

    [Theory]
    [InlineData("\u202Eevil\u202C")]
    [InlineData("a\u2066b\u2069c")]
    [InlineData("a\u2028b\u2029c")]
    [InlineData("a\u200Bb\u200Cc\u200Dd\uFEFFe")]
    public void SanitiseForMessage_ReplacesFormatAndSeparatorCharacters(string raw)
    {
        var cleaned = PolicyLoader.SanitiseForMessage(raw);
        Assert.Equal(raw.Length, cleaned.Length);
        Assert.All(cleaned, c => Assert.True(char.IsLetterOrDigit(c) || c == '?'));
    }

    [Fact]
    public void SanitiseForMessage_NeverSplitsSurrogatePair()
    {
        // 39 ASCII characters then an emoji (two UTF-16 units) straddling the 40-character limit.
        var raw = new string('a', 39) + "\U0001F600" + "tail";
        var cleaned = PolicyLoader.SanitiseForMessage(raw);
        Assert.Equal(new string('a', 39) + "...", cleaned);
        Assert.DoesNotContain(cleaned, c => char.IsSurrogate(c));

        var fits = new string('a', 38) + "\U0001F600" + "tail";
        Assert.Equal(new string('a', 38) + "\U0001F600...", PolicyLoader.SanitiseForMessage(fits));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("on")]
    public void GetOverlayWarning_NoneForUnsetBlankOrRecognised(string? value)
    {
        Assert.Null(PolicyLoader.GetOverlayWarning(value));
    }

    [Fact]
    public void GetOverlayWarning_UnrecognisedBecomesSanitisedEipConfigFinding()
    {
        var warning = PolicyLoader.GetOverlayWarning("fasle\n" + new string('x', 60));
        Assert.NotNull(warning);
        Assert.Equal("EIP_POLICY_OVERLAY: 'fasle?" + new string('x', 34) + "...' is not a boolean; using true", warning);
        var finding = Assert.Single(ConfigFindings.FromWarnings(new[] { warning! }));
        Assert.Equal(GateLogic.ConfigurationRule, finding.Rule);
        Assert.Equal(Severity.Info, finding.Severity);
    }

    [Fact]
    public void KeyWithNoValue_IsTreatedAsMissing_NoWarning()
    {
        var path = WriteTempYaml("secretScan:\n  enabled:\n");
        Assert.Empty(PolicyLoader.GetBooleanWarnings(path));
        Assert.True(PolicyLoader.LoadSecretScan(path).Enabled);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(" FALSE ", false)]
    [InlineData("no", false)]
    [InlineData("off", false)]
    [InlineData("0", false)]
    [InlineData("on", true)]
    [InlineData("garbage", true)]
    public void ParseOverlayEnabled_UsesBooleanSpellings(string? value, bool expected)
    {
        Assert.Equal(expected, PolicyLoader.ParseOverlayEnabled(value));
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

    [Fact]
    public void GetBooleanWarnings_ReviewSuggestionsEnabled_ReportsAnUnrecognisedValue_AndTheFeatureStaysOff()
    {
        var path = WriteTempYaml("review:\n  suggestions:\n    enabled: maybe\n");

        Assert.Equal("review.suggestions.enabled: 'maybe' is not a boolean; using false", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
        Assert.False(PolicyLoader.LoadReviewSuggestions(path).Enabled);
        Assert.Empty(PolicyLoader.GetBooleanWarnings(WriteTempYaml("review:\n  suggestions:\n    enabled: true\n")));
    }
}
