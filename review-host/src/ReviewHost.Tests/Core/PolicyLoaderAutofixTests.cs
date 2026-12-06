using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary><c>ai.autofix</c>: the loader's defaults, the hard maximums, the notes, the validator and the organisation lock (docs/design/ai-autofix.md, step 3d).</summary>
public sealed class PolicyLoaderAutofixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-autofix-{Guid.NewGuid():N}");

    public PolicyLoaderAutofixTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public void NoFileOrNoSection_IsOff_WithTheDesignDefaults()
    {
        foreach (var config in new[] { PolicyLoader.LoadAutofix("/nonexistent/policy.yml"), PolicyLoader.LoadAutofix(Write("ai:\n  enabled: true\n")) })
        {
            Assert.False(config.Enabled);
            Assert.Equal(5, config.MaxFiles);
            Assert.Equal(100, config.MaxChangedLines);
            Assert.Equal(3, config.LineWindow);
            Assert.Null(config.CiFiles);
        }
    }

    [Fact]
    public void TheDefaultPolicy_HasAutofixOff_AndNoValidatorWarning()
    {
        var basePolicy = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");

        Assert.False(PolicyLoader.LoadAutofix(basePolicy).Enabled);
        Assert.Empty(PolicyValidator.Validate(basePolicy));
    }

    [Fact]
    public void ReadsEveryKey()
    {
        var config = PolicyLoader.LoadAutofix(Write("ai:\n  autofix:\n    enabled: true\n    maxFiles: 2\n    maxChangedLines: 40\n    lineWindow: 0\n    ciFiles: [\"build/**\", \"\"]\n"));

        Assert.True(config.Enabled);
        Assert.Equal(2, config.MaxFiles);
        Assert.Equal(40, config.MaxChangedLines);
        Assert.Equal(0, config.LineWindow);
        Assert.Equal(new[] { "build/**" }, config.CiFiles);
    }

    [Theory]
    [InlineData("maybe")]
    [InlineData("[true]")]
    public void Enabled_ThatIsNotARecognisedTrue_IsOff(string value)
    {
        Assert.False(PolicyLoader.LoadAutofix(Write($"ai:\n  autofix:\n    enabled: {value}\n")).Enabled);
    }

    [Fact]
    public void Enabled_ThatIsNotABoolean_IsReportedAsUsingFalse()
    {
        var warnings = PolicyLoader.GetBooleanWarnings(Write("ai:\n  autofix:\n    enabled: maybe\n"));

        Assert.Contains(warnings, w => w.StartsWith("ai.autofix.enabled: 'maybe' is not a boolean; using false", StringComparison.Ordinal));
    }

    [Fact]
    public void Caps_OutsideTheirRange_AreKeptWithinTheHardMaximums_WithANote()
    {
        var path = Write("ai:\n  autofix:\n    maxFiles: 0\n    maxChangedLines: 5000\n    lineWindow: 11\n");

        var config = PolicyLoader.LoadAutofix(path);
        var warnings = PolicyLoader.GetAIConfigWarnings(path);

        Assert.Equal(1, config.MaxFiles);
        Assert.Equal(AutofixConfig.HardMaxChangedLines, config.MaxChangedLines);
        Assert.Equal(AutofixConfig.HardMaxLineWindow, config.LineWindow);
        Assert.Contains("ai.autofix.maxFiles: 0 is outside 1 to 20; using 1", warnings);
        Assert.Contains("ai.autofix.maxChangedLines: 5000 is outside 1 to 800; using 800", warnings);
        Assert.Contains("ai.autofix.lineWindow: 11 is outside 0 to 10; using 10", warnings);
    }

    [Fact]
    public void Caps_ThatAreNotWholeNumbers_UseTheDefault_AndTheValidatorSaysSo()
    {
        var path = Write("ai:\n  autofix:\n    maxFiles: many\n");

        Assert.Equal(5, PolicyLoader.LoadAutofix(path).MaxFiles);
        Assert.Contains("ai.autofix.maxFiles: 'many' is not a whole number; using the default", PolicyValidator.Validate(path));
    }

    [Theory]
    [InlineData("    ciFiles: null\n")]
    [InlineData("    ciFiles: build/**\n")]
    [InlineData("    ciFiles:\n      glob: build/**\n")]
    public void CiFiles_UnsetNullOrNotAList_KeepsTheBuiltInList(string ciFiles)
    {
        Assert.Null(PolicyLoader.LoadAutofix(Write("ai:\n  autofix:\n    enabled: true\n" + ciFiles)).CiFiles);
    }

    [Fact]
    public void CiFiles_EmptyList_TurnsTheDenialOff_WithANoteWhileEnabled()
    {
        var enabled = Write("ai:\n  autofix:\n    enabled: true\n    ciFiles: []\n");
        var disabled = Write("ai:\n  autofix:\n    enabled: false\n    ciFiles: []\n");

        Assert.Empty(PolicyLoader.LoadAutofix(enabled).CiFiles!);
        Assert.Contains(PolicyLoader.GetAIConfigWarnings(enabled), w => w.StartsWith("ai.autofix.ciFiles: an empty list turns off the protection", StringComparison.Ordinal));
        Assert.DoesNotContain(PolicyLoader.GetAIConfigWarnings(disabled), w => w.StartsWith("ai.autofix.ciFiles", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_KnowsEveryKey_AndReportsAnUnknownOne()
    {
        Assert.Empty(PolicyValidator.Validate(Write("ai:\n  autofix:\n    enabled: true\n    maxFiles: 5\n    maxChangedLines: 100\n    lineWindow: 3\n    ciFiles: []\n")));
        Assert.Contains("ai.autofix.output: unknown key; ignored", PolicyValidator.Validate(Write("ai:\n  autofix:\n    output: commit\n")));
    }

    [Fact]
    public void OrganisationLock_OnAutofixKeys_IsAKnownKey_AndRemovesTheRepositoryValue()
    {
        Assert.Empty(OrgPolicyLayer.GetLockWarnings(new[] { "ai.autofix", "ai.autofix.enabled", "ai.autofix.maxFiles", "ai.autofix.maxChangedLines", "ai.autofix.lineWindow", "ai.autofix.ciFiles" }));

        var orgPath = Write("locked:\n  - ai.autofix.enabled\n  - ai.autofix.ciFiles\nai:\n  autofix:\n    enabled: false\n");
        Assert.Null(OrgPolicyLayer.Load(Path.Combine(_dir, "checkout"), orgPath, out var org));
        var repoPath = Write("ai:\n  enabled: true\n  autofix:\n    enabled: true\n    ciFiles: []\n    maxFiles: 2\n");

        var effective = OrgPolicyLayer.Compose(null, org!, repoPath, out var violations);
        var config = PolicyLoader.LoadAutofix(effective);

        Assert.Equal(new[] { "ai.autofix.enabled", "ai.autofix.ciFiles" }, violations);
        Assert.False(config.Enabled);
        Assert.Null(config.CiFiles);
        Assert.Equal(2, config.MaxFiles);
    }
}
