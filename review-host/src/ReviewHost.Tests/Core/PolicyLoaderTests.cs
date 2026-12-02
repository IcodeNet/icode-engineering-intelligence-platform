using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class PolicyLoaderTests : IDisposable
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
        var path = Path.Combine(Path.GetTempPath(), $"eip-test-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    [Fact]
    public void LoadGate_MissingFile_ReturnsDefaults()
    {
        var gate = PolicyLoader.LoadGate("/nonexistent/policy.yml");
        Assert.True(gate.AdvisoryOnly);
        Assert.Equal(Severity.Blocker, gate.FailThreshold);
        Assert.Equal(30, gate.PluginTimeoutSeconds);
    }

    [Fact]
    public void LoadGate_ValidPolicy_ParsesCorrectly()
    {
        var yaml = """
            gate:
              failThreshold: Major
              advisoryOnly: false
              pluginTimeoutSeconds: 10
            """;
        var path = WriteTempYaml(yaml);
        var gate = PolicyLoader.LoadGate(path);
        Assert.False(gate.AdvisoryOnly);
        Assert.Equal(Severity.Major, gate.FailThreshold);
        Assert.Equal(10, gate.PluginTimeoutSeconds);
    }

    [Fact]
    public void LoadArchitecture_EmptyRules_ReturnsEmpty()
    {
        var yaml = """
            architecture:
              forbiddenDependencies: []
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadArchitecture(path);
        Assert.Empty(config.ForbiddenDependencies);
    }

    [Fact]
    public void LoadArchitecture_WithRules_ParsesCorrectly()
    {
        var yaml = """
            architecture:
              forbiddenDependencies:
                - fromPathPrefix: src/ui
                  forbiddenTextPattern: src/backend
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadArchitecture(path);
        Assert.Single(config.ForbiddenDependencies);
        Assert.Equal("src/ui", config.ForbiddenDependencies[0].FromPrefix);
        Assert.Equal("src/backend", config.ForbiddenDependencies[0].ToPrefix);
    }

    [Theory]
    [InlineData("imports", ArchitectureMatchMode.Imports)]
    [InlineData("Imports", ArchitectureMatchMode.Imports)]
    [InlineData("substring", ArchitectureMatchMode.Substring)]
    public void LoadArchitecture_MatchMode_IsParsed(string text, ArchitectureMatchMode expected)
    {
        var path = WriteTempYaml($"architecture:\n  matchMode: {text}\n  forbiddenDependencies:\n    - fromPrefix: a\n      toPrefix: b\n");

        var config = PolicyLoader.LoadArchitecture(path);

        Assert.Equal(expected, config.MatchMode);
        Assert.Empty(config.Warnings);
        Assert.Single(config.ForbiddenDependencies);
    }

    [Fact]
    public void LoadArchitecture_MatchModeAbsent_IsSubstring()
    {
        var path = WriteTempYaml("architecture:\n  forbiddenDependencies:\n    - fromPrefix: a\n      toPrefix: b\n");

        Assert.Equal(ArchitectureMatchMode.Substring, PolicyLoader.LoadArchitecture(path).MatchMode);
    }

    [Fact]
    public void LoadArchitecture_UnknownMatchMode_WarnsAndUsesSubstring()
    {
        var path = WriteTempYaml("architecture:\n  matchMode: strict\n  forbiddenDependencies: []\n");

        var config = PolicyLoader.LoadArchitecture(path);

        Assert.Equal(ArchitectureMatchMode.Substring, config.MatchMode);
        Assert.Contains("architecture.matchMode: 'strict' is not substring or imports; using substring", config.Warnings);
    }

    [Fact]
    public void LoadSecretScan_Disabled_ReturnsDisabled()
    {
        var yaml = """
            secretScan:
              enabled: false
              patterns: []
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadSecretScan(path);
        Assert.False(config.Enabled);
    }

    [Fact]
    public void LoadSecretScan_WithPatterns_ParsesCorrectly()
    {
        var yaml = """
            secretScan:
              enabled: true
              severity: Blocker
              patterns:
                - id: aws-key
                  regex: "AKIA[0-9A-Z]{16}"
                - id: github-pat
                  regex: "ghp_[A-Za-z0-9]{36,}"
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadSecretScan(path);
        Assert.True(config.Enabled);
        Assert.Equal(Severity.Blocker, config.Severity);
        Assert.Equal(2, config.Patterns.Count);
        Assert.Equal("aws-key", config.Patterns[0].Id);
    }

    [Fact]
    public void LoadTestExpectation_Enabled_ParsesCorrectly()
    {
        var yaml = """
            testExpectation:
              enabled: true
              watchPathPrefixes:
                - src/app
              testPathPrefixes:
                - src/app
              testFileNameRegexes:
                - "\\.test\\.ts$"
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadTestExpectation(path);
        Assert.True(config.Enabled);
        Assert.Single(config.WatchPathPrefixes);
        Assert.Single(config.TestFileNameRegexes);
    }

    [Fact]
    public void LoadPrRisk_CustomThresholds()
    {
        var yaml = """
            prRisk:
              enabled: true
              warnIfChangedFilesOver: 20
              warnIfDiffLinesOver: 500
              warnIfDeletesUnderPaths:
                - src/core
              warnIfComponentComplexityOver: 8
              warnIfConditionalLogicOver: 7
              warnIfBranchingLogicOver: 6
              warnIfCyclomaticComplexityOver: 11
              warnIfDataApiDependencyFilesOver: 2
              warnIfRiskScoreOver: 65
              componentPathIndicators: [widget]
              testPathIndicators: [unit-tests]
              apiPathIndicators: [rest]
              criticalPathPrefixes: [src/security]
              weights:
                componentComplexity: 0.20
                filesTouched: 0.10
                conditionalLogic: 0.15
                branchingLogic: 0.05
                cyclomaticComplexity: 0.20
                dataApiDependency: 0.10
                testImpact: 0.10
                riskUnknowns: 0.10
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadPrRisk(path);
        Assert.True(config.Enabled);
        Assert.Equal(20, config.WarnIfChangedFilesOver);
        Assert.Equal(500, config.WarnIfDiffLinesOver);
        Assert.Single(config.WarnIfDeletesUnderPaths);
        Assert.Equal(8, config.WarnIfComponentComplexityOver);
        Assert.Equal(7, config.WarnIfConditionalLogicOver);
        Assert.Equal(6, config.WarnIfBranchingLogicOver);
        Assert.Equal(11, config.WarnIfCyclomaticComplexityOver);
        Assert.Equal(2, config.WarnIfDataApiDependencyFilesOver);
        Assert.Equal(65, config.WarnIfRiskScoreOver);
        Assert.Single(config.ComponentPathIndicators);
        Assert.Single(config.TestPathIndicators);
        Assert.Single(config.ApiPathIndicators);
        Assert.Single(config.CriticalPathPrefixes);
        Assert.Equal(0.20, config.Weights.ComponentComplexity);
        Assert.Equal(0.10, config.Weights.FilesTouched);
        Assert.Equal(0.15, config.Weights.ConditionalLogic);
        Assert.Equal(0.05, config.Weights.BranchingLogic);
        Assert.Equal(0.20, config.Weights.CyclomaticComplexity);
        Assert.Equal(0.10, config.Weights.DataApiDependency);
        Assert.Equal(0.10, config.Weights.TestImpact);
        Assert.Equal(0.10, config.Weights.RiskUnknowns);
    }

    [Fact]
    public void LoadPrRisk_MissingSection_ReturnsDefaults()
    {
        var yaml = "gate:\n  advisoryOnly: true";
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadPrRisk(path);
        Assert.True(config.Enabled);
        Assert.Equal(50, config.WarnIfChangedFilesOver);
        Assert.Equal(1500, config.WarnIfDiffLinesOver);
        Assert.Equal(20, config.WarnIfComponentComplexityOver);
        Assert.Equal(20, config.WarnIfConditionalLogicOver);
        Assert.Equal(10, config.WarnIfBranchingLogicOver);
        Assert.Equal(30, config.WarnIfCyclomaticComplexityOver);
        Assert.Equal(3, config.WarnIfDataApiDependencyFilesOver);
        Assert.Equal(70, config.WarnIfRiskScoreOver);
        Assert.Contains("components", config.ComponentPathIndicators);
        Assert.Contains("__tests__", config.TestPathIndicators);
        Assert.Contains("api", config.ApiPathIndicators);
        Assert.Equal(0.12, config.Weights.ComponentComplexity);
        Assert.Equal(0.16, config.Weights.FilesTouched);
    }

    // --- Overlay tests ---

    [Fact]
    public void GetEffectivePolicyPath_OverlayDisabled_ReturnsRepoPath()
    {
        var basePath = WriteTempYaml("gate:\n  advisoryOnly: true");
        var repoPath = WriteTempYaml("gate:\n  advisoryOnly: false");
        var result = PolicyLoader.GetEffectivePolicyPath(basePath, repoPath, overlayEnabled: false);
        Assert.Equal(repoPath, result);
    }

    [Fact]
    public void GetEffectivePolicyPath_NoBase_ReturnsRepoPath()
    {
        var repoPath = WriteTempYaml("gate:\n  advisoryOnly: true");
        var result = PolicyLoader.GetEffectivePolicyPath("/nonexistent.yml", repoPath, overlayEnabled: true);
        Assert.Equal(repoPath, result);
    }

    [Fact]
    public void GetEffectivePolicyPath_NoRepo_ReturnsBasePath()
    {
        var basePath = WriteTempYaml("gate:\n  advisoryOnly: true");
        var result = PolicyLoader.GetEffectivePolicyPath(basePath, "/nonexistent.yml", overlayEnabled: true);
        Assert.Equal(basePath, result);
    }

    [Fact]
    public void GetEffectivePolicyPath_Overlay_RepoSectionOverridesBase()
    {
        var basePath = WriteTempYaml("""
            gate:
              advisoryOnly: true
              failThreshold: Blocker
            secretScan:
              enabled: true
              severity: Blocker
              patterns:
                - id: base-pattern
                  regex: "BASE_SECRET"
            prRisk:
              enabled: true
              warnIfChangedFilesOver: 50
            """);

        var repoPath = WriteTempYaml("""
            gate:
              advisoryOnly: false
              failThreshold: Major
            """);

        var effectivePath = PolicyLoader.GetEffectivePolicyPath(basePath, repoPath, overlayEnabled: true);
        _tempFiles.Add(effectivePath);

        // Gate should come from repo (advisoryOnly: false)
        var gate = PolicyLoader.LoadGate(effectivePath);
        Assert.False(gate.AdvisoryOnly);
        Assert.Equal(Severity.Major, gate.FailThreshold);

        // SecretScan should come from base (repo didn't define it)
        var secretScan = PolicyLoader.LoadSecretScan(effectivePath);
        Assert.True(secretScan.Enabled);
        Assert.Single(secretScan.Patterns);
        Assert.Equal("base-pattern", secretScan.Patterns[0].Id);

        // PrRisk should come from base
        var prRisk = PolicyLoader.LoadPrRisk(effectivePath);
        Assert.True(prRisk.Enabled);
        Assert.Equal(50, prRisk.WarnIfChangedFilesOver);
    }

    [Fact]
    public void GetEffectivePolicyPath_Overlay_RepoFullPolicy_RepoWinsEverywhere()
    {
        var basePath = WriteTempYaml("""
            gate:
              advisoryOnly: true
            secretScan:
              enabled: true
              patterns:
                - id: base-only
                  regex: "BASE"
            """);

        var repoPath = WriteTempYaml("""
            gate:
              advisoryOnly: false
            secretScan:
              enabled: true
              severity: Major
              patterns:
                - id: repo-pattern
                  regex: "REPO"
            """);

        var effectivePath = PolicyLoader.GetEffectivePolicyPath(basePath, repoPath, overlayEnabled: true);
        _tempFiles.Add(effectivePath);

        var gate = PolicyLoader.LoadGate(effectivePath);
        Assert.False(gate.AdvisoryOnly);

        var secretScan = PolicyLoader.LoadSecretScan(effectivePath);
        Assert.Single(secretScan.Patterns);
        Assert.Equal("repo-pattern", secretScan.Patterns[0].Id);
    }

    // --- Plugin enablement ---

    [Fact]
    public void LoadPluginConfig_MissingFile_ReturnsEmpty()
    {
        var config = PolicyLoader.LoadPluginConfig("/nonexistent/policy.yml");
        Assert.NotNull(config);
        Assert.Empty(config);
    }

    [Fact]
    public void LoadPluginConfig_MissingSection_ReturnsEmpty()
    {
        var yaml = "gate:\n  advisoryOnly: true";
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadPluginConfig(path);
        Assert.NotNull(config);
        Assert.Empty(config);
    }

    [Fact]
    public void LoadPluginConfig_WithSection_EnabledTrue_ParsesCorrectly()
    {
        var yaml = """
            plugins:
              ArchitectureBoundary:
                enabled: true
              SecretScan:
                enabled: true
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadPluginConfig(path);
        Assert.True(config.TryGetValue("ArchitectureBoundary", out var ab) && ab);
        Assert.True(config.TryGetValue("SecretScan", out var ss) && ss);
    }

    [Fact]
    public void LoadPluginConfig_WithSection_EnabledFalse_ExcludesPlugin()
    {
        var yaml = """
            plugins:
              SecretScan:
                enabled: false
              ArchitectureBoundary:
                enabled: true
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadPluginConfig(path);
        Assert.True(config.TryGetValue("SecretScan", out var ss) && !ss);
        Assert.True(config.TryGetValue("ArchitectureBoundary", out var ab) && ab);
    }

    [Fact]
    public void LoadPluginConfig_CaseInsensitive_MatchesPluginName()
    {
        var yaml = """
            plugins:
              secretscan:
                enabled: false
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadPluginConfig(path);
        Assert.True(config.TryGetValue("SecretScan", out var enabled));
        Assert.False(enabled);
    }

    // --- Advisory-only plugins ---

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_MissingFile_ReturnsEmpty()
    {
        var set = PolicyLoader.LoadAdvisoryOnlyPluginNames("/nonexistent/policy.yml");
        Assert.NotNull(set);
        Assert.Empty(set);
    }

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_MissingSection_ReturnsEmpty()
    {
        var yaml = "gate:\n  advisoryOnly: true";
        var path = WriteTempYaml(yaml);
        var set = PolicyLoader.LoadAdvisoryOnlyPluginNames(path);
        Assert.NotNull(set);
        Assert.Empty(set);
    }

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_AdvisoryOnlyTrue_Included()
    {
        var yaml = """
            plugins:
              ReasoningStub:
                enabled: true
                advisoryOnly: true
              ArchitectureBoundary:
                enabled: true
            """;
        var path = WriteTempYaml(yaml);
        var set = PolicyLoader.LoadAdvisoryOnlyPluginNames(path);
        Assert.Contains("ReasoningStub", set);
        Assert.DoesNotContain("ArchitectureBoundary", set);
    }

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_AdvisoryOnlyFalse_Excluded()
    {
        var yaml = """
            plugins:
              SecretScan:
                enabled: true
                advisoryOnly: false
            """;
        var path = WriteTempYaml(yaml);
        var set = PolicyLoader.LoadAdvisoryOnlyPluginNames(path);
        Assert.DoesNotContain("SecretScan", set);
    }

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_CaseInsensitive()
    {
        var yaml = """
            plugins:
              reasoningstub:
                advisoryOnly: true
            """;
        var path = WriteTempYaml(yaml);
        var set = PolicyLoader.LoadAdvisoryOnlyPluginNames(path);
        Assert.Contains("ReasoningStub", set);
    }

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_ReasoningStub_DefaultAdvisoryOnlyTrue()
    {
        var yaml = """
            plugins:
              ReasoningStub:
                enabled: true
            """;
        var path = WriteTempYaml(yaml);
        var set = PolicyLoader.LoadAdvisoryOnlyPluginNames(path);
        Assert.Contains("ReasoningStub", set);
    }

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_ReasoningStub_ExplicitFalse_StillAdvisoryOnly()
    {
        var yaml = """
            plugins:
              ReasoningStub:
                enabled: true
                advisoryOnly: false
            """;
        var path = WriteTempYaml(yaml);
        var set = PolicyLoader.LoadAdvisoryOnlyPluginNames(path);
        Assert.Contains("ReasoningStub", set);
    }

    [Fact]
    public void LoadCrossRepo_MissingFile_ReturnsDefaults()
    {
        var config = PolicyLoader.LoadCrossRepo("/nonexistent/policy.yml");
        Assert.False(config.Enabled);
        Assert.Empty(config.ForbiddenCrossings);
    }

    [Fact]
    public void LoadCrossRepo_EnabledWithCrossings_ParsesCorrectly()
    {
        var yaml = """
            crossRepo:
              enabled: true
              forbiddenCrossings:
                - fromPrefix: apps/web
                  toPrefix: orders-api/
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadCrossRepo(path);
        Assert.True(config.Enabled);
        Assert.Single(config.ForbiddenCrossings);
        Assert.Equal("apps/web", config.ForbiddenCrossings[0].FromPrefix);
        Assert.Equal("orders-api/", config.ForbiddenCrossings[0].ToPrefix);
    }

    [Fact]
    public void LoadCrossRepo_RepositoriesKey_IsIgnoredAndCrossingsStillLoad()
    {
        var yaml = """
            crossRepo:
              enabled: true
              repositories:
                - name: acme-orders-web
                  dependsOn: [acme-orders-api]
              forbiddenCrossings:
                - fromPrefix: src/clients
                  toPrefix: acme-orders-db
            """;
        var config = PolicyLoader.LoadCrossRepo(WriteTempYaml(yaml));
        Assert.True(config.Enabled);
        var crossing = Assert.Single(config.ForbiddenCrossings);
        Assert.Equal("src/clients", crossing.FromPrefix);
        Assert.Equal("acme-orders-db", crossing.ToPrefix);
    }

    [Fact]
    public void LoadBusinessContext_MissingFile_ReturnsDefaults()
    {
        var config = PolicyLoader.LoadBusinessContext("/nonexistent/policy.yml");
        Assert.False(config.Enabled);
        Assert.True(config.WorkItemLinkCheckEnabled);
        Assert.Null(config.WorkItemBaseUrl);
    }

    [Fact]
    public void LoadBusinessContext_EnabledWithUrl_ParsesCorrectly()
    {
        var yaml = """
            businessContext:
              enabled: true
              workItemLinkCheckEnabled: true
              workItemBaseUrl: "https://dev.azure.com/org/project"
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadBusinessContext(path);
        Assert.True(config.Enabled);
        Assert.True(config.WorkItemLinkCheckEnabled);
        Assert.Equal("https://dev.azure.com/org/project", config.WorkItemBaseUrl);
    }

    [Fact]
    public void LoadBusinessContext_WorkItemLinkCheckDisabled()
    {
        var yaml = """
            businessContext:
              enabled: true
              workItemLinkCheckEnabled: false
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadBusinessContext(path);
        Assert.True(config.Enabled);
        Assert.False(config.WorkItemLinkCheckEnabled);
    }

    [Fact]
    public void LoadBusinessContext_WorkItemRequireRefTrue()
    {
        var yaml = """
            businessContext:
              enabled: true
              workItemLinkCheckEnabled: true
              workItemRequireRef: true
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadBusinessContext(path);
        Assert.True(config.Enabled);
        Assert.True(config.WorkItemLinkCheckEnabled);
        Assert.True(config.WorkItemRequireRef);
    }

    [Fact]
    public void LoadBusinessContext_FetchFullContextAndAzureDevOpsOrgProject()
    {
        var yaml = """
            businessContext:
              enabled: true
              fetchFullContext: true
              azureDevOpsOrg: "myorg"
              azureDevOpsProject: "MyProject"
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadBusinessContext(path);
        Assert.True(config.Enabled);
        Assert.True(config.FetchFullContext);
        Assert.Equal("myorg", config.AzureDevOpsOrg);
        Assert.Equal("MyProject", config.AzureDevOpsProject);
    }

    [Fact]
    public void LoadBusinessContext_DefaultPolicyFile_LoadsExpectedValues()
    {
        var policyDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "policy"));
        var policyPath = Path.Combine(policyDir, "policy.yml");
        if (!File.Exists(policyPath))
            return; // skip when default policy not present (e.g. run from different cwd)
        var config = PolicyLoader.LoadBusinessContext(policyPath);
        Assert.True(config.Enabled);
        Assert.True(config.WorkItemLinkCheckEnabled);
        Assert.False(config.WorkItemRequireRef);
        Assert.Null(config.WorkItemBaseUrl); // company-specific; set in the repo policy, not the default
        Assert.False(config.FetchFullContext);
        Assert.Null(config.AzureDevOpsOrg);
        Assert.Null(config.AzureDevOpsProject);
    }

    [Fact]
    public void LoadIncidentFeedback_MissingFile_ReturnsDefaults()
    {
        var config = PolicyLoader.LoadIncidentFeedback("/nonexistent/policy.yml");
        Assert.False(config.Enabled);
        Assert.Null(config.IncidentDataPath);
    }

    [Fact]
    public void LoadIncidentFeedback_EnabledWithPath_ParsesCorrectly()
    {
        var yaml = """
            incidentFeedback:
              enabled: true
              incidentDataPath: "/path/to/incidents.json"
            """;
        var path = WriteTempYaml(yaml);
        var config = PolicyLoader.LoadIncidentFeedback(path);
        Assert.True(config.Enabled);
        Assert.Equal("/path/to/incidents.json", config.IncidentDataPath);
    }

    [Fact]
    public void LoadGate_ReadsNewFindingsOnly_DefaultingToFalse()
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-gate-nfo-{Guid.NewGuid():N}.yml");
        try
        {
            File.WriteAllText(path, "gate:\n  advisoryOnly: false\n");
            Assert.False(PolicyLoader.LoadGate(path).NewFindingsOnly);
            File.WriteAllText(path, "gate:\n  advisoryOnly: false\n  newFindingsOnly: true\n");
            Assert.True(PolicyLoader.LoadGate(path).NewFindingsOnly);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadPrRisk_PerFunctionLimits_DefaultTo15_AndReadTheirKeys()
    {
        var defaults = PolicyLoader.LoadPrRisk(WriteTempYaml("prRisk:\n  enabled: true\n"));
        Assert.Equal(15, defaults.WarnIfFunctionCyclomaticOver);
        Assert.Equal(15, defaults.WarnIfFunctionCognitiveOver);
        Assert.Equal(15, defaults.WarnIfFunctionConditionalOver);
        Assert.Equal(15, defaults.WarnIfFunctionBranchingOver);
        Assert.Equal(15, PolicyLoader.LoadPrRisk("/nonexistent/policy.yml").WarnIfFunctionCyclomaticOver);

        var custom = PolicyLoader.LoadPrRisk(WriteTempYaml("""
            prRisk:
              warnIfCyclomaticComplexityOver: 100
              warnIfFunctionCyclomaticOver: 10
              warnIfFunctionCognitiveOver: 12
              warnIfFunctionConditionalOver: 9
              warnIfFunctionBranchingOver: 20
            """));
        Assert.Equal(100, custom.WarnIfCyclomaticComplexityOver);
        Assert.Equal(10, custom.WarnIfFunctionCyclomaticOver);
        Assert.Equal(12, custom.WarnIfFunctionCognitiveOver);
        Assert.Equal(9, custom.WarnIfFunctionConditionalOver);
        Assert.Equal(20, custom.WarnIfFunctionBranchingOver);
    }

    [Fact]
    public void BasePolicy_SetsThePerFunctionLimitsToTheirDefaults()
    {
        var basePolicy = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");
        var fromFile = PolicyLoader.LoadPrRisk(basePolicy);
        var defaults = new PrRiskConfig();

        Assert.Equal(defaults.WarnIfFunctionCyclomaticOver, fromFile.WarnIfFunctionCyclomaticOver);
        Assert.Equal(defaults.WarnIfFunctionCognitiveOver, fromFile.WarnIfFunctionCognitiveOver);
        Assert.Equal(defaults.WarnIfFunctionConditionalOver, fromFile.WarnIfFunctionConditionalOver);
        Assert.Equal(defaults.WarnIfFunctionBranchingOver, fromFile.WarnIfFunctionBranchingOver);
    }
}
