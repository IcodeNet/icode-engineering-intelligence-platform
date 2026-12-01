using System.Linq;
using ReviewHost.Contracts;
using YamlDotNet.Serialization;

namespace ReviewHost.Core;

/// <summary>
/// Loads gate config from policy.yml (gate section only). supports base + overlay merge.
/// </summary>
public static class PolicyLoader
{
    private static readonly string[] PolicySections = ["gate", "architecture", "secretScan", "testExpectation", "prRisk", "suppressions", "inlineSuppressions", "plugins", "ai", "persistence", "crossRepo", "businessContext", "incidentFeedback"];

    /// <summary>
    /// Returns path to effective policy (base + repo overlay). When overlay enabled and both paths exist,
    /// merges per-section (repo overrides base); writes to a temp file and returns that path. Otherwise returns
    /// repo path if it exists, else base path (no temp file).
    /// </summary>
    public static string GetEffectivePolicyPath(string? basePath, string? repoPath, bool overlayEnabled = true)
    {
        var hasBase = !string.IsNullOrWhiteSpace(basePath) && File.Exists(basePath);
        var hasRepo = !string.IsNullOrWhiteSpace(repoPath) && File.Exists(repoPath);

        if (!overlayEnabled || !hasBase || !hasRepo)
        {
            if (!overlayEnabled)
                Console.WriteLine("Policy overlay: disabled (EIP_POLICY_OVERLAY=false).");
            else if (hasRepo && !hasBase)
                Console.WriteLine($"Policy overlay: repo policy only (no base found). Using {repoPath}");
            else if (hasBase && !hasRepo)
                Console.WriteLine($"Policy overlay: base policy only (no repo override found). Using {basePath}");

            if (hasRepo) return repoPath!;
            if (hasBase) return basePath!;
            return repoPath ?? basePath ?? "";
        }

        Console.WriteLine($"Policy overlay: merging base ({basePath}) + repo ({repoPath}).");
        var baseRoot = DeserializeRoot(basePath!);
        var repoRoot = DeserializeRoot(repoPath!);
        var merged = new Dictionary<string, object>();

        foreach (var kv in baseRoot)
            merged[kv.Key] = kv.Value;

        var fromRepo = new List<string>();
        var fromBase = new List<string>();
        foreach (var section in PolicySections)
        {
            if (repoRoot.TryGetValue(section, out var repoVal) && repoVal != null)
            {
                merged[section] = repoVal;
                fromRepo.Add(section);
            }
            else
            {
                fromBase.Add(section);
            }
        }

        if (repoRoot.TryGetValue("schemaVersion", out var sv) && sv != null)
            merged["schemaVersion"] = sv;

        if (fromRepo.Count > 0)
            Console.WriteLine($"  repo overrides: {string.Join(", ", fromRepo)}");
        if (fromBase.Count > 0)
            Console.WriteLine($"  base defaults:  {string.Join(", ", fromBase)}");

        var serializer = new SerializerBuilder().Build();
        var yaml = serializer.Serialize(merged);
        var tempPath = Path.Combine(Path.GetTempPath(), $"eip-effective-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(tempPath, yaml);
        return tempPath;
    }

    public static GateConfig LoadGate(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new GateConfig();

        var yaml = File.ReadAllText(policyPath);
        var deserializer = new DeserializerBuilder()
            .IgnoreUnmatchedProperties()
            .Build();

        var root = deserializer.Deserialize<Dictionary<string, object>>(yaml);
        if (root == null || !root.TryGetValue("gate", out var gateObj) || gateObj is not Dictionary<object, object> gate)
            return new GateConfig();

        var failThreshold = Severity.Blocker;
        var advisoryOnly = true;
        var pluginTimeoutSeconds = 30;

        if (GetString(gate, "failThreshold") is { } ftStr && Enum.TryParse<Severity>(ftStr, ignoreCase: true, out var sev))
            failThreshold = sev;
        if (GetString(gate, "advisoryOnly") is { } aoStr)
            advisoryOnly = aoStr.Trim().ToLowerInvariant() is "true" or "1";
        if (GetInt(gate, "pluginTimeoutSeconds") is { } pt)
            pluginTimeoutSeconds = pt > 0 ? pt : 30;

        return new GateConfig { FailThreshold = failThreshold, AdvisoryOnly = advisoryOnly, PluginTimeoutSeconds = pluginTimeoutSeconds };
    }

    private static string? GetString(Dictionary<object, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var v))
            return null;
        return v?.ToString();
    }

    private static int? GetInt(Dictionary<object, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var v))
            return null;
        if (v is int i)
            return i;
        if (v is long l)
            return (int)l;
        if (v is string s && int.TryParse(s, out var parsed))
            return parsed;
        return null;
    }

    private static double? GetDouble(Dictionary<object, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var v))
            return null;
        if (v is double d)
            return d;
        if (v is float f)
            return f;
        if (v is decimal m)
            return (double)m;
        if (v is int i)
            return i;
        if (v is long l)
            return l;
        if (v is string s && double.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static Dictionary<object, object>? GetSection(Dictionary<string, object> root, string key)
    {
        if (root == null || !root.TryGetValue(key, out var obj) || obj == null)
            return null;
        if (obj is Dictionary<object, object> section)
            return section;
        // Merged policy (temp YAML) can deserialize nested mappings as Dictionary<string, object>.
        if (obj is Dictionary<string, object> stringDict)
        {
            var sectionObj = new Dictionary<object, object>();
            foreach (var kv in stringDict)
                sectionObj[kv.Key] = kv.Value;
            return sectionObj;
        }
        return null;
    }

    private static List<object>? GetList(Dictionary<object, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var v))
            return null;
        if (v is List<object> list)
            return list;
        if (v is IEnumerable<object> seq)
            return seq.ToList();
        return null;
    }

    /// <summary>Load architecture section (forbiddenDependencies).</summary>
    public static ArchitectureConfig LoadArchitecture(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new ArchitectureConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "architecture");
        if (section == null)
            return new ArchitectureConfig();
        var list = GetList(section, "forbiddenDependencies");
        if (list == null || list.Count == 0)
            return new ArchitectureConfig();
        var rules = new List<ArchitectureRule>();
        foreach (var item in list)
        {
            if (item is Dictionary<object, object> d)
            {
                var from = GetString(d, "fromPathPrefix") ?? GetString(d, "fromPrefix") ?? GetString(d, "from") ?? "";
                var to = GetString(d, "toPrefix") ?? GetString(d, "forbiddenTextPattern") ?? GetString(d, "to") ?? "";
                if (!string.IsNullOrWhiteSpace(from) && !string.IsNullOrWhiteSpace(to))
                    rules.Add(new ArchitectureRule(from, to));
            }
        }
        return new ArchitectureConfig { ForbiddenDependencies = rules };
    }

    /// <summary>Load secretScan section (enabled, severity, patterns).</summary>
    public static SecretScanConfig LoadSecretScan(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new SecretScanConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "secretScan");
        if (section == null)
            return new SecretScanConfig();
        var enabled = GetString(section, "enabled")?.ToLowerInvariant() is not "false";
        var severity = Severity.Blocker;
        if (GetString(section, "severity") is { } sevStr && Enum.TryParse<Severity>(sevStr, ignoreCase: true, out var s))
            severity = s;
        var patterns = new List<SecretPattern>();
        var patternList = GetList(section, "patterns");
        if (patternList != null)
        {
            foreach (var item in patternList)
            {
                if (item is Dictionary<object, object> d && GetString(d, "id") is { } id && GetString(d, "regex") is { } regex)
                    patterns.Add(new SecretPattern(id, regex));
            }
        }
        return new SecretScanConfig { Enabled = enabled, Severity = severity, Patterns = patterns };
    }

    /// <summary>Load testExpectation section.</summary>
    public static TestExpectationConfig LoadTestExpectation(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new TestExpectationConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "testExpectation");
        if (section == null)
            return new TestExpectationConfig();
        var enabled = GetString(section, "enabled")?.ToLowerInvariant() is "true";
        var watch = GetStringList(section, "watchPathPrefixes");
        var test = GetStringList(section, "testPathPrefixes");
        var regexes = GetStringList(section, "testFileNameRegexes");
        return new TestExpectationConfig { Enabled = enabled, WatchPathPrefixes = watch, TestPathPrefixes = test, TestFileNameRegexes = regexes };
    }

    /// <summary>Load prRisk section.</summary>
    public static PrRiskConfig LoadPrRisk(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new PrRiskConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "prRisk");
        if (section == null)
            return new PrRiskConfig();
        var enabled = GetString(section, "enabled")?.ToLowerInvariant() is not "false";
        var filesOver = GetInt(section, "warnIfChangedFilesOver") ?? 50;
        var linesOver = GetInt(section, "warnIfDiffLinesOver") ?? 1500;
        var deletePaths = GetStringList(section, "warnIfDeletesUnderPaths");
        var componentComplexityOver = GetInt(section, "warnIfComponentComplexityOver") ?? 20;
        var conditionalLogicOver = GetInt(section, "warnIfConditionalLogicOver") ?? 20;
        var branchingLogicOver = GetInt(section, "warnIfBranchingLogicOver") ?? 10;
        var cyclomaticComplexityOver = GetInt(section, "warnIfCyclomaticComplexityOver") ?? 30;
        var dataApiDependencyFilesOver = GetInt(section, "warnIfDataApiDependencyFilesOver") ?? 3;
        var riskScoreOver = GetInt(section, "warnIfRiskScoreOver") ?? 70;
        var componentPathIndicators = GetStringList(section, "componentPathIndicators");
        var testPathIndicators = GetStringList(section, "testPathIndicators");
        var apiPathIndicators = GetStringList(section, "apiPathIndicators");
        var criticalPathPrefixes = GetStringList(section, "criticalPathPrefixes");

        var dimensionAnalyzersEnabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (section.TryGetValue("dimensions", out var dimensionsObj) && dimensionsObj is Dictionary<object, object> dimensionsSection
            && dimensionsSection.TryGetValue("analyzers", out var analyzersObj) && analyzersObj is Dictionary<object, object> analyzersMap)
        {
            foreach (var kv in analyzersMap)
            {
                var name = kv.Key?.ToString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                var entry = kv.Value as Dictionary<object, object>;
                var on = entry == null || GetString(entry, "enabled")?.Trim().ToLowerInvariant() is not "false" and not "0";
                dimensionAnalyzersEnabled[name] = on;
            }
        }

        var weights = new PrRiskDimensionWeights();
        if (section.TryGetValue("weights", out var weightsObj) && weightsObj is Dictionary<object, object> weightsSection)
        {
            weights = new PrRiskDimensionWeights
            {
                ComponentComplexity = GetDouble(weightsSection, "componentComplexity") ?? weights.ComponentComplexity,
                FilesTouched = GetDouble(weightsSection, "filesTouched") ?? weights.FilesTouched,
                ConditionalLogic = GetDouble(weightsSection, "conditionalLogic") ?? weights.ConditionalLogic,
                BranchingLogic = GetDouble(weightsSection, "branchingLogic") ?? weights.BranchingLogic,
                CyclomaticComplexity = GetDouble(weightsSection, "cyclomaticComplexity") ?? weights.CyclomaticComplexity,
                DataApiDependency = GetDouble(weightsSection, "dataApiDependency") ?? weights.DataApiDependency,
                TestImpact = GetDouble(weightsSection, "testImpact") ?? weights.TestImpact,
                RiskUnknowns = GetDouble(weightsSection, "riskUnknowns") ?? weights.RiskUnknowns
            };
        }

        return new PrRiskConfig
        {
            Enabled = enabled,
            WarnIfChangedFilesOver = filesOver,
            WarnIfDiffLinesOver = linesOver,
            WarnIfDeletesUnderPaths = deletePaths,
            WarnIfComponentComplexityOver = componentComplexityOver,
            WarnIfConditionalLogicOver = conditionalLogicOver,
            WarnIfBranchingLogicOver = branchingLogicOver,
            WarnIfCyclomaticComplexityOver = cyclomaticComplexityOver,
            WarnIfDataApiDependencyFilesOver = dataApiDependencyFilesOver,
            WarnIfRiskScoreOver = riskScoreOver,
            ComponentPathIndicators = componentPathIndicators.Count > 0 ? componentPathIndicators : new[] { "component", "components", ".tsx", ".jsx" },
            TestPathIndicators = testPathIndicators.Count > 0 ? testPathIndicators : new[] { "test", "tests", "spec", "__tests__" },
            ApiPathIndicators = apiPathIndicators.Count > 0 ? apiPathIndicators : new[] { "api", "client", "controller", "endpoint", "contract", "swagger", "openapi" },
            CriticalPathPrefixes = criticalPathPrefixes,
            DimensionAnalyzersEnabled = dimensionAnalyzersEnabled,
            Weights = weights
        };
    }

    /// <summary>Load plugins section (plugin name -> enabled). Missing section or entry = enabled by default.</summary>
    public static IReadOnlyDictionary<string, bool> LoadPluginConfig(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new Dictionary<string, bool>();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "plugins");
        if (section == null)
            return new Dictionary<string, bool>();

        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in section)
        {
            var name = kv.Key?.ToString();
            if (string.IsNullOrWhiteSpace(name))
                continue;
            var enabled = true;
            if (kv.Value is Dictionary<object, object> pluginEntry)
            {
                var enabledStr = GetString(pluginEntry, "enabled");
                if (enabledStr != null)
                    enabled = enabledStr.Trim().ToLowerInvariant() is "true" or "1";
            }
            result[name] = enabled;
        }
        return result;
    }

    /// <summary>
    /// Returns plugin names with advisoryOnly: true. Those findings are excluded from the gate.
    /// AI plugins (<see cref="AIPluginNames"/>) are always advisory-only: an entry for one is included
    /// whatever its advisoryOnly value, and the gate excludes AI findings even without an entry.
    /// </summary>
    public static IReadOnlySet<string> LoadAdvisoryOnlyPluginNames(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "plugins");
        if (section == null)
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in section)
        {
            var name = kv.Key?.ToString();
            if (string.IsNullOrWhiteSpace(name))
                continue;
            if (kv.Value is Dictionary<object, object> pluginEntry)
            {
                var ao = GetString(pluginEntry, "advisoryOnly");
                var isExplicitFalse = ao?.Trim().ToLowerInvariant() is "false" or "0";
                var isExplicitTrue = ao?.Trim().ToLowerInvariant() is "true" or "1";
                if (AIPluginNames.IsAIPlugin(name))
                {
                    result.Add(name);
                    continue;
                }
                if (isExplicitFalse)
                    continue;
                if (isExplicitTrue)
                    result.Add(name);
            }
        }
        return result;
    }

    /// <summary>Returns AI plugin names whose policy entry sets advisoryOnly: false. The setting is ignored because AI findings never gate.</summary>
    public static IReadOnlyList<string> LoadIgnoredAIAdvisoryOverrides(string policyPath)
    {
        var result = new List<string>();
        if (!File.Exists(policyPath))
            return result;
        var section = GetSection(DeserializeRoot(policyPath), "plugins");
        if (section == null)
            return result;
        foreach (var kv in section)
        {
            var name = kv.Key?.ToString();
            if (!AIPluginNames.IsAIPlugin(name) || kv.Value is not Dictionary<object, object> entry)
                continue;
            if (GetString(entry, "advisoryOnly")?.Trim().ToLowerInvariant() is "false" or "0")
                result.Add(name!);
        }
        return result;
    }

    /// <summary>Load suppressions section from policy.</summary>
    public static IReadOnlyList<PolicySuppression> LoadSuppressions(string policyPath)
    {
        if (!File.Exists(policyPath))
            return Array.Empty<PolicySuppression>();
        var root = DeserializeRoot(policyPath);
        if (!root.TryGetValue("suppressions", out var suppObj))
            return Array.Empty<PolicySuppression>();
        if (suppObj is not List<object> list)
            return Array.Empty<PolicySuppression>();

        var result = new List<PolicySuppression>();
        foreach (var item in list)
        {
            if (item is not Dictionary<object, object> d)
                continue;
            var rule = GetString(d, "rule");
            if (string.IsNullOrWhiteSpace(rule))
                continue;

            DateTime? expires = null;
            if (GetString(d, "expires") is { } expStr && DateTime.TryParse(expStr, out var exp))
                expires = exp;

            result.Add(new PolicySuppression
            {
                Rule = rule,
                FileGlob = GetString(d, "file"),
                Reason = GetString(d, "reason") ?? "Suppressed by policy",
                Expires = expires
            });
        }
        return result;
    }

    /// <summary>
    /// Returns whether inline <c>eip-ignore</c> markers suppress findings. Reads <c>inlineSuppressions.enabled</c>;
    /// a missing file, section or key means true. The setting is a separate section because <c>suppressions</c> is a list.
    /// </summary>
    public static bool LoadInlineSuppressionsEnabled(string policyPath)
    {
        if (!File.Exists(policyPath))
            return true;
        var section = GetSection(DeserializeRoot(policyPath), "inlineSuppressions");
        if (section == null)
            return true;
        return GetString(section, "enabled")?.Trim().ToLowerInvariant() is not "false" and not "0";
    }

    /// <summary>Load AI code review configuration.</summary>
    public static AIConfig LoadAIConfig(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new AIConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "ai");
        if (section == null)
            return new AIConfig();
        var enabled = GetString(section, "enabled")?.ToLowerInvariant() is "true" or "1";
        var deployment = GetString(section, "deployment") ?? "gpt-4o";
        var maxTokens = GetInt(section, "maxTokens") ?? 4096;
        var budget = 0.10m;
        if (GetString(section, "costBudgetPerRun") is { } budgetStr && decimal.TryParse(budgetStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var b))
            budget = b;
        var promptVersion = GetString(section, "promptVersion") ?? "v1";
        var systemPrompt = GetString(section, "systemPrompt");
        var systemPromptOverrides = GetStringDictionary(section, "systemPromptOverrides");
        return new AIConfig { Enabled = enabled, Deployment = deployment, MaxTokens = maxTokens, CostBudgetPerRun = budget, PromptVersion = promptVersion, SystemPrompt = systemPrompt, SystemPromptOverrides = systemPromptOverrides };
    }

    /// <summary>Load persistence configuration (Azure Blob Storage).</summary>
    public static PersistenceConfig LoadPersistenceConfig(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new PersistenceConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "persistence");
        if (section == null)
            return new PersistenceConfig();
        var enabled = GetString(section, "enabled")?.ToLowerInvariant() is "true" or "1";
        var containerName = GetString(section, "containerName") ?? "eip-findings";
        return new PersistenceConfig { Enabled = enabled, ContainerName = containerName };
    }

    /// <summary>Load cross-repo and architecture drift configuration.</summary>
    public static CrossRepoConfig LoadCrossRepo(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new CrossRepoConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "crossRepo");
        if (section == null)
            return new CrossRepoConfig();
        var enabled = GetString(section, "enabled")?.ToLowerInvariant() is "true" or "1";

        var repos = new List<CrossRepoRepository>();
        var repoList = GetList(section, "repositories");
        if (repoList != null)
        {
            foreach (var item in repoList)
            {
                if (item is not Dictionary<object, object> d)
                    continue;
                var name = GetString(d, "name") ?? "";
                var dependsOn = GetStringList(d, "dependsOn");
                var boundaryPaths = GetStringList(d, "boundaryPaths");
                repos.Add(new CrossRepoRepository(name, dependsOn, boundaryPaths));
            }
        }

        var crossings = new List<CrossRepoForbiddenCrossing>();
        var crossingList = GetList(section, "forbiddenCrossings");
        if (crossingList != null)
        {
            foreach (var item in crossingList)
            {
                if (item is not Dictionary<object, object> d)
                    continue;
                var fromLayer = GetString(d, "fromLayer");
                var toLayer = GetString(d, "toLayer");
                var fromPrefix = GetString(d, "fromPrefix");
                var toPrefix = GetString(d, "toPrefix");
                if (string.IsNullOrWhiteSpace(fromLayer) && string.IsNullOrWhiteSpace(fromPrefix))
                    continue;
                if (string.IsNullOrWhiteSpace(toLayer) && string.IsNullOrWhiteSpace(toPrefix))
                    continue;
                crossings.Add(new CrossRepoForbiddenCrossing(fromLayer, toLayer, fromPrefix, toPrefix));
            }
        }

        return new CrossRepoConfig { Enabled = enabled, Repositories = repos, ForbiddenCrossings = crossings };
    }

    /// <summary>Load business context configuration (work-item linkage).</summary>
    public static BusinessContextConfig LoadBusinessContext(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new BusinessContextConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "businessContext");
        if (section == null)
            return new BusinessContextConfig();
        var enabled = GetString(section, "enabled")?.ToLowerInvariant() is "true" or "1";
        var workItemLinkCheckEnabled = GetString(section, "workItemLinkCheckEnabled")?.ToLowerInvariant() is not "false" and not "0";
        var workItemRequireRef = GetString(section, "workItemRequireRef")?.ToLowerInvariant() is "true" or "1";
        var workItemBaseUrl = GetString(section, "workItemBaseUrl");
        var fetchFullContext = GetString(section, "fetchFullContext")?.ToLowerInvariant() is "true" or "1";
        var azureDevOpsOrg = GetString(section, "azureDevOpsOrg");
        var azureDevOpsProject = GetString(section, "azureDevOpsProject");
        return new BusinessContextConfig
        {
            Enabled = enabled,
            WorkItemLinkCheckEnabled = workItemLinkCheckEnabled,
            WorkItemRequireRef = workItemRequireRef,
            WorkItemBaseUrl = workItemBaseUrl,
            FetchFullContext = fetchFullContext,
            AzureDevOpsOrg = azureDevOpsOrg,
            AzureDevOpsProject = azureDevOpsProject
        };
    }

    /// <summary>Load incident feedback configuration.</summary>
    public static IncidentFeedbackConfig LoadIncidentFeedback(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new IncidentFeedbackConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "incidentFeedback");
        if (section == null)
            return new IncidentFeedbackConfig();
        var enabled = GetString(section, "enabled")?.ToLowerInvariant() is "true" or "1";
        var incidentDataPath = GetString(section, "incidentDataPath");
        return new IncidentFeedbackConfig { Enabled = enabled, IncidentDataPath = incidentDataPath };
    }

    private static Dictionary<string, object> DeserializeRoot(string policyPath)
    {
        var yaml = File.ReadAllText(policyPath);
        var deserializer = new DeserializerBuilder().IgnoreUnmatchedProperties().Build();
        var root = deserializer.Deserialize<Dictionary<string, object>>(yaml);
        return root ?? new Dictionary<string, object>();
    }

    private static IReadOnlyList<string> GetStringList(Dictionary<object, object> dict, string key)
    {
        var list = GetList(dict, key);
        if (list == null) return Array.Empty<string>();
        return list.Select(x => x?.ToString() ?? "").Where(s => !string.IsNullOrEmpty(s)).ToList();
    }

    /// <summary>Get a nested map as string->string (e.g. ai.systemPromptOverrides).</summary>
    private static IReadOnlyDictionary<string, string> GetStringDictionary(Dictionary<object, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var v) || v == null)
            return new Dictionary<string, string>();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (v is Dictionary<object, object> nested)
        {
            foreach (var kv in nested)
            {
                var k = kv.Key?.ToString()?.Trim();
                var val = kv.Value?.ToString() ?? "";
                if (!string.IsNullOrEmpty(k))
                    result[k] = val;
            }
        }
        else if (v is Dictionary<string, object> stringNested)
        {
            foreach (var kv in stringNested)
            {
                var k = kv.Key?.Trim();
                if (!string.IsNullOrEmpty(k))
                    result[k] = kv.Value?.ToString() ?? "";
            }
        }
        return result;
    }
}

/// <summary>A policy-level suppression entry.</summary>
public sealed record PolicySuppression
{
    public required string Rule { get; init; }
    public string? FileGlob { get; init; }
    public string Reason { get; init; } = "Suppressed by policy";
    public DateTime? Expires { get; init; }
}
