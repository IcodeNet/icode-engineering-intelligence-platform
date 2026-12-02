using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class PolicyValidatorTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles)
        {
            try { File.Delete(f); } catch { }
        }
    }

    private string WriteTemp(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-validate-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    private IReadOnlyList<string> Validate(string yaml) => PolicyValidator.Validate(WriteTemp(yaml));

    [Fact]
    public void BasePolicy_HasNoWarnings()
    {
        var basePolicy = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");
        Assert.Empty(PolicyValidator.Validate(basePolicy));
    }

    [Fact]
    public void KnownKeysOfEverySection_HaveNoWarnings()
    {
        var yaml = """
            schemaVersion: "1.0"
            gate: { failThreshold: Major, advisoryOnly: false, pluginTimeoutSeconds: 20 }
            architecture:
              matchMode: imports
              forbiddenDependencies:
                - { fromPrefix: client, toPrefix: server }
            paths:
              exclude: ["**/dist/**", "src/legacy/**"]
            secretScan:
              enabled: true
              severity: Blocker
              patterns:
                - { id: token, regex: "tok_[a-z]+" }
              excludePaths: ["docs/samples/**"]
            testExpectation: { enabled: true, watchPathPrefixes: [src], testPathPrefixes: [tests], testFileNameRegexes: ["Tests?$"] }
            prRisk:
              warnIfRiskScoreOver: 60
              warnIfFunctionCyclomaticOver: 12
              warnIfFunctionCognitiveOver: 12
              warnIfFunctionConditionalOver: 12
              warnIfFunctionBranchingOver: 12
              dimensions:
                analyzers:
                  BlastRadius: { enabled: false }
              weights: { filesTouched: 0.2 }
            suppressions:
              - { rule: SecretScan, file: "tests/**", reason: fixtures, expires: "2030-01-31" }
            inlineSuppressions: { enabled: false }
            plugins:
              PrRisk: { enabled: true, advisoryOnly: true }
            ai: { enabled: false, maxTokens: 100, costBudgetPerRun: 0.5, systemPromptOverrides: { "src/ui": "Review the UI." } }
            persistence: { enabled: false, containerName: findings }
            crossRepo:
              enabled: true
              forbiddenCrossings: [ { fromLayer: ui, toLayer: data } ]
            businessContext: { enabled: true, workItemBaseUrl: "https://example.test/wi" }
            incidentFeedback: { enabled: false, incidentDataPath: "" }
            review:
              suggestions: { enabled: true }
            customRules:
              enabled: true
              rules:
                - { id: no-var, pattern: '^var', replacement: 'let' }
            """;
        Assert.Empty(Validate(yaml));
    }

    [Fact]
    public void UnknownSection_IsReported()
    {
        var warnings = Validate("gate:\n  advisoryOnly: true\nsecretScann:\n  enabled: true\n");
        Assert.Equal("Policy: unknown section 'secretScann'; ignored", Assert.Single(warnings));
    }

    [Fact]
    public void UnknownKey_IsReportedWithItsPath()
    {
        var warnings = Validate("secretScan:\n  enabeld: true\nprRisk:\n  weights:\n    filesTouchd: 0.1\n");
        Assert.Contains("secretScan.enabeld: unknown key; ignored", warnings);
        Assert.Contains("prRisk.weights.filesTouchd: unknown key; ignored", warnings);
        Assert.Equal(2, warnings.Count);
    }

    [Fact]
    public void CrossRepoRepositories_IsReportedOnceAsHavingNoEffect()
    {
        var warnings = Validate("""
            crossRepo:
              enabled: true
              repositories:
                - name: acme-orders-web
                  dependsOn: [acme-orders-api]
                  boundaryPaths: [src/clients]
              forbiddenCrossings:
                - { fromPrefix: src/clients, toPrefix: acme-orders-db }
            """);
        Assert.Equal(
            "crossRepo.repositories: has no effect; no check reads it. Remove it; use forbiddenCrossings to declare boundaries.",
            Assert.Single(warnings));
        var finding = Assert.Single(ConfigFindings.FromWarnings(warnings));
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal(GateLogic.ConfigurationRule, finding.Rule);
    }

    [Fact]
    public void CrossRepoRepositories_EmptyList_IsStillReported()
    {
        var warnings = Validate("crossRepo:\n  enabled: true\n  repositories: []\n");
        Assert.Contains("crossRepo.repositories: has no effect", Assert.Single(warnings));
    }

    [Fact]
    public void CrossRepoOtherUnknownKey_IsStillAnUnknownKey()
    {
        var warnings = Validate("crossRepo:\n  enabled: true\n  repos: []\n");
        Assert.Equal("crossRepo.repos: unknown key; ignored", Assert.Single(warnings));
    }

    [Fact]
    public void ListWhereMapExpected_IsReported()
    {
        var warnings = Validate("gate:\n  - advisoryOnly\n");
        Assert.Equal("gate: expected a map, found a list; using the default", Assert.Single(warnings));
    }

    [Fact]
    public void MapWhereListExpected_IsReported()
    {
        var warnings = Validate("suppressions:\n  rule: SecretScan\ntestExpectation:\n  watchPathPrefixes:\n    src: x\n");
        Assert.Contains("suppressions: expected a list, found a map; using the default", warnings);
        Assert.Contains("testExpectation.watchPathPrefixes: expected a list, found a map; using the default", warnings);
    }

    [Fact]
    public void ScalarWhereListExpected_IsReported()
    {
        var warnings = Validate("testExpectation:\n  watchPathPrefixes: src\n");
        Assert.Equal("testExpectation.watchPathPrefixes: expected a list, found a single value; using the default", Assert.Single(warnings));
    }

    [Fact]
    public void NonNumberThresholds_AreReported()
    {
        var warnings = Validate("gate:\n  pluginTimeoutSeconds: soon\nprRisk:\n  warnIfRiskScoreOver: high\n  warnIfDiffLinesOver: 1.5\n  weights:\n    filesTouched: heavy\nai:\n  costBudgetPerRun: cheap\n");
        Assert.Contains("gate.pluginTimeoutSeconds: 'soon' is not a whole number; using the default", warnings);
        Assert.Contains("prRisk.warnIfRiskScoreOver: 'high' is not a whole number; using the default", warnings);
        Assert.Contains("prRisk.warnIfDiffLinesOver: '1.5' is not a whole number; using the default", warnings);
        Assert.Contains("prRisk.weights.filesTouched: 'heavy' is not a number; using the default", warnings);
        Assert.Contains("ai.costBudgetPerRun: 'cheap' is not a number; using the default", warnings);
        Assert.Equal(5, warnings.Count);
    }

    [Theory]
    [InlineData("1,000")]
    [InlineData("$5")]
    [InlineData("(5)")]
    public void NumberKeys_ValidatorAndLoaderAgree_OnTextThatIsNotAPlainNumber(string text)
    {
        var path = WriteTemp($"ai:\n  costBudgetPerRun: \"{text}\"\n");
        Assert.Contains($"ai.costBudgetPerRun: '{text}' is not a number; using the default", PolicyValidator.Validate(path));
        Assert.Equal(new AIConfig().CostBudgetPerRun, PolicyLoader.LoadAIConfig(path).CostBudgetPerRun);
    }

    [Theory]
    [InlineData("0.25", 0.25)]
    [InlineData("1e-1", 0.1)]
    [InlineData("+2", 2)]
    public void NumberKeys_ValidatorAndLoaderAgree_OnPlainNumbers(string text, double expected)
    {
        var path = WriteTemp($"prRisk:\n  weights:\n    filesTouched: \"{text}\"\n");
        Assert.Empty(PolicyValidator.Validate(path));
        Assert.Equal(expected, PolicyLoader.LoadPrRisk(path).Weights.FilesTouched, 6);
    }

    [Fact]
    public void ManyProblems_AreCappedWithOneSummaryWarning()
    {
        var keys = string.Join("", Enumerable.Range(0, 25).Select(i => $"  bad{i}: 1\n"));
        var warnings = Validate("gate:\n" + keys);
        Assert.Equal(PolicyValidator.MaxWarnings + 1, warnings.Count);
        Assert.Equal("gate.bad0: unknown key; ignored", warnings[0]);
        Assert.Equal("Policy: 5 more problems not listed", warnings[^1]);
    }

    [Fact]
    public void ExactlyTheCap_HasNoSummaryWarning()
    {
        var keys = string.Join("", Enumerable.Range(0, PolicyValidator.MaxWarnings).Select(i => $"  bad{i}: 1\n"));
        var warnings = Validate("gate:\n" + keys);
        Assert.Equal(PolicyValidator.MaxWarnings, warnings.Count);
        Assert.DoesNotContain(warnings, w => w.Contains("more problem"));
    }

    [Fact]
    public void OneOverTheCap_SummaryIsSingular()
    {
        var keys = string.Join("", Enumerable.Range(0, PolicyValidator.MaxWarnings + 1).Select(i => $"  bad{i}: 1\n"));
        Assert.Equal("Policy: 1 more problem not listed", Validate("gate:\n" + keys)[^1]);
    }

    [Fact]
    public void ListItems_AreCheckedWithTheirIndex()
    {
        var warnings = Validate("suppressions:\n  - rule: SecretScan\n  - rule: [a, b]\n  - just text\n  - rule: X\n    extra: 1\n");
        Assert.Contains("suppressions[1].rule: expected a string, found a list; using the default", warnings);
        Assert.Contains("suppressions[2]: expected a map, found a single value; using the default", warnings);
        Assert.Contains("suppressions[3].extra: unknown key; ignored", warnings);
        Assert.Equal(3, warnings.Count);
    }

    [Fact]
    public void NamedEntries_AreCheckedUnderTheirName()
    {
        var warnings = Validate("plugins:\n  SecretScan: false\n  PrRisk:\n    enabled: true\n    avisoryOnly: true\nprRisk:\n  dimensions:\n    analyzers:\n      BlastRadius: { enable: false }\n");
        Assert.Contains("plugins.SecretScan: expected a map, found a single value; using the default", warnings);
        Assert.Contains("plugins.PrRisk.avisoryOnly: unknown key; ignored", warnings);
        Assert.Contains("prRisk.dimensions.analyzers.BlastRadius.enable: unknown key; ignored", warnings);
        Assert.Equal(3, warnings.Count);
    }

    [Fact]
    public void BooleanKeyHoldingAMap_IsReported_AndBooleanTextIsLeftToTheBooleanWarnings()
    {
        var warnings = Validate("secretScan:\n  enabled:\n    value: true\nprRisk:\n  enabled: maybe\n");
        Assert.Equal("secretScan.enabled: expected a boolean, found a map; using the default", Assert.Single(warnings));
    }

    [Fact]
    public void NullValues_AreNotReportedAsWrongTypes()
    {
        Assert.Empty(Validate("gate:\nsecretScan:\n  enabled:\n  patterns:\nplugins:\n  PrRisk:\n"));
    }

    [Fact]
    public void EchoedNames_AreSanitised()
    {
        var longName = new string('k', 60);
        var warnings = Validate($"\"bad\\nname\": 1\n\"\\u202Eevil\": 1\ngate:\n  {longName}: 1\n");
        Assert.Contains("Policy: unknown section 'bad?name'; ignored", warnings);
        Assert.Contains("Policy: unknown section '?evil'; ignored", warnings);
        var truncated = Assert.Single(warnings, w => w.StartsWith("gate.", StringComparison.Ordinal));
        Assert.Equal($"gate.{new string('k', 40)}...: unknown key; ignored", truncated);
        Assert.All(warnings, w => Assert.False(w.Contains('\n')));
    }

    [Fact]
    public void EchoedValues_AreSanitised()
    {
        var warnings = Validate("gate:\n  pluginTimeoutSeconds: \"ten\\nseconds\"\n");
        Assert.Equal("gate.pluginTimeoutSeconds: 'ten?seconds' is not a whole number; using the default", Assert.Single(warnings));
    }

    [Theory]
    [InlineData("")]
    [InlineData("# only a comment\n")]
    [InlineData("- a\n- b\n")]
    [InlineData("gate: [unclosed\n")]
    [InlineData("just text")]
    public void BadOrEmptyPolicy_NeverThrows(string yaml)
    {
        var warnings = Validate(yaml);
        Assert.All(warnings, w => Assert.StartsWith("Policy: could not be read", w, StringComparison.Ordinal));
    }

    [Fact]
    public void MissingFileOrPath_HasNoWarnings()
    {
        Assert.Empty(PolicyValidator.Validate(null));
        Assert.Empty(PolicyValidator.Validate(""));
        Assert.Empty(PolicyValidator.Validate(Path.Combine(Path.GetTempPath(), $"eip-missing-{Guid.NewGuid():N}.yml")));
    }

    [Fact]
    public void MergedPolicy_KeepsUnknownRepoSections_SoTheyAreReported()
    {
        var basePath = WriteTemp("gate:\n  advisoryOnly: true\n");
        var repoPath = WriteTemp("gate:\n  advisoryOnly: true\nsecretScann:\n  enabled: true\n");
        var effective = PolicyLoader.GetEffectivePolicyPath(basePath, repoPath, overlayEnabled: true);
        _tempFiles.Add(effective);
        Assert.Equal("Policy: unknown section 'secretScann'; ignored", Assert.Single(PolicyValidator.Validate(effective)));
    }

    [Fact]
    public void Warnings_BecomeInfoConfigFindingsThatNeverGate()
    {
        var warnings = Validate("secretScann:\n  enabled: true\n");
        var findings = ConfigFindings.FromWarnings(warnings).ToList();
        var finding = Assert.Single(findings);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal(GateLogic.ConfigurationRule, finding.Rule);
        var gate = new GateConfig { FailThreshold = Severity.Info, AdvisoryOnly = false };
        Assert.True(GateLogic.Passes(findings, gate, new HashSet<string>()));
    }

    [Fact]
    public void LoadersStillReadAPolicyWithUnknownKeys()
    {
        var path = WriteTemp("gate:\n  failThreshold: Major\n  advisoryOnly: false\n  mystery: 1\nsecretScann: {}\n");
        var gate = PolicyLoader.LoadGate(path);
        Assert.Equal(Severity.Major, gate.FailThreshold);
        Assert.False(gate.AdvisoryOnly);
    }


    [Fact]
    public void ReviewSuggestions_UnknownKeyAndWrongShape_AreReported()
    {
        Assert.Equal("review.suggestions.enabld: unknown key; ignored", Assert.Single(Validate("review:\n  suggestions:\n    enabld: true\n")));
        Assert.Equal("review.suggestions: expected a map, found a single value; using the default", Assert.Single(Validate("review:\n  suggestions: true\n")));
        Assert.Equal("review.suggestion: unknown key; ignored", Assert.Single(Validate("review:\n  suggestion:\n    enabled: true\n")));
    }

    [Fact]
    public void CustomRuleReplacement_MustBeAScalar()
    {
        var warnings = Validate("customRules:\n  rules:\n    - id: a\n      pattern: x\n      replacement: [a, b]\n");

        Assert.Equal("customRules.rules[0].replacement: expected a string, found a list; using the default", Assert.Single(warnings));
    }
}
