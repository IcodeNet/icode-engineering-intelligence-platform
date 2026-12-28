using System.Linq;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using YamlDotNet.Serialization;

namespace ReviewHost.Core;

/// <summary>
/// Loads gate config from policy.yml (gate section only). supports base + overlay merge.
/// </summary>
public static class PolicyLoader
{
    private static readonly string[] PolicySections = PolicySchema.SectionNames.ToArray();

    /// <summary>
    /// Returns path to effective policy (base + repo overlay). When overlay enabled and both paths exist,
    /// merges per-section (repo overrides base); writes to a temp file and returns that path. Otherwise returns
    /// repo path if it exists, else base path (no temp file). <paramref name="log"/> receives the progress lines (the console when null).
    /// </summary>
    public static string GetEffectivePolicyPath(string? basePath, string? repoPath, bool overlayEnabled = true, Action<string>? log = null)
    {
        Action<string> write = log ?? (message => Console.WriteLine(message));
        var hasBase = !string.IsNullOrWhiteSpace(basePath) && File.Exists(basePath);
        var hasRepo = !string.IsNullOrWhiteSpace(repoPath) && File.Exists(repoPath);

        if (!overlayEnabled || !hasBase || !hasRepo)
            return SinglePolicyPath(basePath, repoPath, overlayEnabled, hasBase, hasRepo, write);

        write($"Policy overlay: merging base ({basePath}) + repo ({repoPath}).");
        var baseRoot = DeserializeRoot(basePath!);
        var repoRoot = DeserializeRoot(repoPath!);
        return WriteEffectivePolicy(MergePolicyRoots(baseRoot, repoRoot, write));
    }

    /// <summary>The path of <see cref="GetEffectivePolicyPath"/> when there is nothing to merge: the repo policy if it exists, else the base policy, else the path as given.</summary>
    private static string SinglePolicyPath(string? basePath, string? repoPath, bool overlayEnabled, bool hasBase, bool hasRepo, Action<string> write)
    {
        if (!overlayEnabled)
            write("Policy overlay: disabled (EIP_POLICY_OVERLAY=false).");
        else if (hasRepo && !hasBase)
            write($"Policy overlay: repo policy only (no base found). Using {repoPath}");
        else if (hasBase && !hasRepo)
            write($"Policy overlay: base policy only (no repo override found). Using {basePath}");

        if (hasRepo) return repoPath!;
        if (hasBase) return basePath!;
        return repoPath ?? basePath ?? "";
    }

    /// <summary>The base policy with each section of the repo policy that has a value in its place, the repo's <c>schemaVersion</c> and its keys outside the table; logs the source of each section.</summary>
    private static Dictionary<string, object> MergePolicyRoots(Dictionary<string, object> baseRoot, Dictionary<string, object> repoRoot, Action<string> write)
    {
        var merged = new Dictionary<string, object>();

        foreach (var kv in baseRoot)
            merged[kv.Key] = kv.Value;

        var fromRepo = new List<string>();
        var fromBase = new List<string>();
        OverrideSectionsFromRepo(merged, repoRoot, fromRepo, fromBase);
        CopyRepoExtras(merged, repoRoot);

        if (fromRepo.Count > 0)
            write($"  repo overrides: {string.Join(", ", fromRepo)}");
        if (fromBase.Count > 0)
            write($"  base defaults:  {string.Join(", ", fromBase)}");
        return merged;
    }

    /// <summary>Puts each section of the repo policy that has a value into <paramref name="merged"/>, and lists each section by the policy it comes from.</summary>
    private static void OverrideSectionsFromRepo(Dictionary<string, object> merged, Dictionary<string, object> repoRoot, List<string> fromRepo, List<string> fromBase)
    {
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
    }

    /// <summary>Copies the repo's <c>schemaVersion</c>, then its keys outside the table, into <paramref name="merged"/>.</summary>
    private static void CopyRepoExtras(Dictionary<string, object> merged, Dictionary<string, object> repoRoot)
    {
        if (repoRoot.TryGetValue("schemaVersion", out var sv) && sv != null)
            merged["schemaVersion"] = sv;

        // Keys outside the table are ignored by the loaders; they stay in the effective policy so PolicyValidator can report them.
        foreach (var kv in repoRoot)
        {
            if (kv.Value != null && kv.Key != "schemaVersion" && !PolicySections.Contains(kv.Key))
                merged[kv.Key] = kv.Value;
        }
    }

    /// <summary>Writes the merged policy to a new temp file and returns its path.</summary>
    private static string WriteEffectivePolicy(Dictionary<string, object> merged)
    {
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

        var root = DeserializeRoot(policyPath);
        if (!root.TryGetValue("gate", out var gateObj) || gateObj is not Dictionary<object, object> gate)
            return new GateConfig();

        var failThreshold = Severity.Blocker;
        var advisoryOnly = true;
        var pluginTimeoutSeconds = 30;
        var newFindingsOnly = GetBool(gate, "newFindingsOnly", false);

        if (GetString(gate, "failThreshold") is { } ftStr && Enum.TryParse<Severity>(ftStr, ignoreCase: true, out var sev))
            failThreshold = sev;
        advisoryOnly = GetBool(gate, "advisoryOnly", true);
        if (GetInt(gate, "pluginTimeoutSeconds") is { } pt)
            pluginTimeoutSeconds = pt > 0 ? pt : 30;

        return new GateConfig { FailThreshold = failThreshold, AdvisoryOnly = advisoryOnly, NewFindingsOnly = newFindingsOnly, PluginTimeoutSeconds = pluginTimeoutSeconds };
    }

    private static readonly string[] TrueSpellings = ["true", "yes", "on", "1"];
    private static readonly string[] FalseSpellings = ["false", "no", "off", "0"];

    /// <summary>
    /// Parses a policy boolean. Accepts, trimmed and case-insensitive, true/false, yes/no, on/off and 1/0
    /// (the spellings YAML scalars take). Null, empty or any other text returns <paramref name="defaultValue"/>
    /// and sets <paramref name="recognised"/> to false.
    /// </summary>
    public static bool ParseBool(string? value, bool defaultValue, out bool recognised)
    {
        var v = value?.Trim().ToLowerInvariant();
        if (v != null && TrueSpellings.Contains(v))
        {
            recognised = true;
            return true;
        }
        if (v != null && FalseSpellings.Contains(v))
        {
            recognised = true;
            return false;
        }
        recognised = false;
        return defaultValue;
    }

    /// <summary>Keys whose unrecognised value means false even though a missing key means true.</summary>
    private static bool IsFailClosed(string section, string key) => section == "inlineSuppressions" && key == "enabled";

    private static bool GetBool(Dictionary<object, object> dict, string key, bool defaultValue) =>
        ParseBool(GetString(dict, key), defaultValue, out _);

    /// <summary>
    /// Reads the <c>EIP_POLICY_OVERLAY</c> setting with <see cref="ParseBool"/>. An unset, empty or unrecognised value
    /// means the overlay is enabled.
    /// </summary>
    public static bool ParseOverlayEnabled(string? value) => ParseBool(value, true, out _);

    private const int MaxEchoedValueLength = 40;

    /// <summary>
    /// Returns a warning when <c>EIP_POLICY_OVERLAY</c> is set to text that is not a boolean, otherwise null.
    /// An unset or blank value produces no warning. The echoed value is passed through <see cref="SanitiseForMessage"/>.
    /// </summary>
    public static string? GetOverlayWarning(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        ParseBool(value, true, out var recognised);
        return recognised ? null : $"EIP_POLICY_OVERLAY: '{SanitiseForMessage(value)}' is not a boolean; using true";
    }

    /// <summary>
    /// Makes a policy value safe to echo in a finding message. Control characters (including newlines), Unicode
    /// format characters (bidirectional controls, zero-width characters, byte order mark) and line or paragraph
    /// separators become <c>?</c>. Text longer than 40 characters is cut at a text-element boundary (never inside a
    /// surrogate pair or a combining sequence) to at most 40 characters, followed by <c>...</c>. The policy can come
    /// from a pull request head, so its text is untrusted.
    /// </summary>
    public static string SanitiseForMessage(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        var cleaned = new string(value.Select(c => TextNormaliser.IsUnsafeForMessage(c) ? '?' : c).ToArray());
        if (cleaned.Length <= MaxEchoedValueLength)
            return cleaned;
        var cut = 0;
        foreach (var start in System.Globalization.StringInfo.ParseCombiningCharacters(cleaned))
        {
            if (start > MaxEchoedValueLength)
                break;
            cut = start;
        }
        return cleaned[..cut] + "...";
    }

    /// <summary>
    /// Policy boolean keys: section, key and the value used when the key is missing. An unrecognised value also
    /// uses that default, except <c>inlineSuppressions.enabled</c>, which treats it as false (see <see cref="LoadInlineSuppressionsEnabled"/>).
    /// </summary>
    private static readonly (string Section, string Key, bool Default)[] BooleanKeys =
    [
        ("gate", "advisoryOnly", true),
        ("gate", "newFindingsOnly", false),
        ("secretScan", "enabled", true),
        ("customRules", "enabled", true),
        ("actionPinning", "enabled", false),
        ("actionPinning", "honourLockfile", true),
        ("testExpectation", "enabled", false),
        ("changedLineCoverage", "enabled", false),
        ("dependencyReview", "enabled", false),
        ("aiInventory", "enabled", false),
        ("prRisk", "enabled", true),
        ("inlineSuppressions", "enabled", true),
        ("ai", "enabled", false),
        ("ai", "allowPrivateNetwork", false),
        ("persistence", "enabled", false),
        ("crossRepo", "enabled", false),
        ("incidentFeedback", "enabled", false),
        ("businessContext", "enabled", false),
        ("businessContext", "workItemLinkCheckEnabled", true),
        ("businessContext", "workItemRequireRef", false),
        ("businessContext", "fetchFullContext", false),
        ("dashboard", "details", true),
    ];

    /// <summary>The <c>report.&lt;name&gt;.enabled</c> switches and their defaults, in the order their boolean warnings are listed.</summary>
    private static readonly (string Name, bool Default)[] ReportBooleanSwitches =
    [
        ("reviewEffort", true), ("walkthrough", true), ("relatedPullRequests", true), ("preMergeChecks", true), ("checkRuns", false),
        ("mergeRisk", true), ("securitySurface", true), ("changeType", true), ("reviewDetails", true), ("agentPrompt", true), ("sinceLastReview", true)
    ];

    /// <summary>
    /// Returns one warning per policy boolean whose value is present but not a recognised boolean, for example
    /// <c>secretScan.enabled: 'off-ish' is not a boolean; using true</c>. The loaders apply the documented
    /// default for those keys (false for <c>inlineSuppressions.enabled</c>). The echoed value is passed through <see cref="SanitiseForMessage"/>. A map or list value is left to <see cref="PolicyValidator"/>, so a container on a boolean key produces one warning in total. A missing file, section or key produces no warning.
    /// </summary>
    public static IReadOnlyList<string> GetBooleanWarnings(string policyPath)
    {
        var warnings = new List<string>();
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return warnings;
        var root = DeserializeRoot(policyPath);

        AddSectionBooleanWarnings(root, warnings);
        AddSwitchBooleanWarnings(root, warnings);
        AddReportBooleanWarnings(root, warnings);
        if (GetSection(root, "templates") is { } templatesSection && AsMap(templatesSection, "issueForms") is { } issueFormsMap)
            AddBooleanWarning(warnings, issueFormsMap, "templates.issueForms.", "enabled", false);
        AddPrHygieneBooleanWarnings(root, warnings);
        AddPluginBooleanWarnings(root, warnings);
        AddAnalyzerBooleanWarnings(root, warnings);
        return warnings;
    }

    /// <summary>Adds the warning for <paramref name="key"/> of <paramref name="dict"/> when its value is present but not a recognised boolean (<see cref="GetBooleanWarnings"/>).</summary>
    private static void AddBooleanWarning(List<string> warnings, Dictionary<object, object> dict, string path, string key, bool defaultValue)
    {
        // A map or list is a wrong-type problem that PolicyValidator reports once; it is not boolean text.
        if (dict.TryGetValue(key, out var value) && value is not null and not string && value is System.Collections.IEnumerable)
            return;
        var raw = GetString(dict, key);
        if (raw == null)
            return;
        ParseBool(raw, defaultValue, out var recognised);
        if (!recognised)
            warnings.Add($"{SanitiseForMessage(path)}{key}: '{SanitiseForMessage(raw)}' is not a boolean; using {(defaultValue ? "true" : "false")}");
    }

    /// <summary>The boolean warnings of the top-level section keys (<see cref="BooleanKeys"/>).</summary>
    private static void AddSectionBooleanWarnings(Dictionary<string, object> root, List<string> warnings)
    {
        foreach (var (sectionName, key, def) in BooleanKeys)
        {
            var section = GetSection(root, sectionName);
            if (section != null)
                AddBooleanWarning(warnings, section, sectionName + ".", key, IsFailClosed(sectionName, key) ? false : def);
        }
    }

    /// <summary>The boolean warnings of <c>review.suggestions.enabled</c> and <c>ai.autofix.enabled</c>.</summary>
    private static void AddSwitchBooleanWarnings(Dictionary<string, object> root, List<string> warnings)
    {
        if (GetSection(root, "review") is { } review && review.TryGetValue("suggestions", out var suggestionsNode) && suggestionsNode is Dictionary<object, object> suggestions)
            AddBooleanWarning(warnings, suggestions, "review.suggestions.", "enabled", false);

        if (GetSection(root, "ai") is { } aiSection && AsMap(aiSection, "autofix") is { } autofix)
            AddBooleanWarning(warnings, autofix, "ai.autofix.", "enabled", false);
    }

    /// <summary>The boolean warnings of the <c>report.&lt;name&gt;.enabled</c> switches (<see cref="ReportBooleanSwitches"/>).</summary>
    private static void AddReportBooleanWarnings(Dictionary<string, object> root, List<string> warnings)
    {
        if (GetSection(root, "report") is not { } reportSection)
            return;
        foreach (var (name, defaultValue) in ReportBooleanSwitches)
        {
            if (AsMap(reportSection, name) is { } switchMap)
                AddBooleanWarning(warnings, switchMap, $"report.{name}.", "enabled", defaultValue);
        }
    }

    /// <summary>The boolean warnings of the <c>prHygiene</c> rules: each rule's <c>enabled</c>, then the other boolean keys of <c>linkedIssue</c>, <c>scope</c> and <c>overrides</c>.</summary>
    private static void AddPrHygieneBooleanWarnings(Dictionary<string, object> root, List<string> warnings)
    {
        if (GetSection(root, "prHygiene") is not { } prHygiene)
            return;
        foreach (var rule in new[] { "title", "description", "linkedWorkItem", "linkedIssue", "scope", "docstrings" })
        {
            if (AsMap(prHygiene, rule) is { } ruleMap)
                AddBooleanWarning(warnings, ruleMap, $"prHygiene.{rule}.", "enabled", false);
        }
        if (AsMap(prHygiene, "linkedIssue") is { } linkedIssueMap)
        {
            AddBooleanWarning(warnings, linkedIssueMap, "prHygiene.linkedIssue.", "allowClosedCompleted", false);
            AddBooleanWarning(warnings, linkedIssueMap, "prHygiene.linkedIssue.", "requireClosingReference", true);
        }
        if (AsMap(prHygiene, "scope") is { } scopeMap)
            AddBooleanWarning(warnings, scopeMap, "prHygiene.scope.", "requireDeclared", false);
        if (AsMap(prHygiene, "overrides") is { } overridesMap)
            AddBooleanWarning(warnings, overridesMap, "prHygiene.overrides.", "enabled", false);
    }

    /// <summary>The boolean warnings of <c>plugins.&lt;name&gt;.enabled</c> and <c>plugins.&lt;name&gt;.advisoryOnly</c>.</summary>
    private static void AddPluginBooleanWarnings(Dictionary<string, object> root, List<string> warnings)
    {
        if (GetSection(root, "plugins") is not { } plugins)
            return;
        foreach (var kv in plugins)
        {
            var name = kv.Key?.ToString();
            if (string.IsNullOrWhiteSpace(name) || kv.Value is not Dictionary<object, object> entry)
                continue;
            AddBooleanWarning(warnings, entry, $"plugins.{name}.", "enabled", true);
            AddBooleanWarning(warnings, entry, $"plugins.{name}.", "advisoryOnly", false);
        }
    }

    /// <summary>The boolean warnings of <c>prRisk.dimensions.analyzers.&lt;name&gt;.enabled</c>.</summary>
    private static void AddAnalyzerBooleanWarnings(Dictionary<string, object> root, List<string> warnings)
    {
        var prRisk = GetSection(root, "prRisk");
        if (prRisk != null && prRisk.TryGetValue("dimensions", out var dims) && dims is Dictionary<object, object> dimMap
            && dimMap.TryGetValue("analyzers", out var an) && an is Dictionary<object, object> analyzers)
        {
            foreach (var kv in analyzers)
            {
                var name = kv.Key?.ToString();
                if (!string.IsNullOrWhiteSpace(name) && kv.Value is Dictionary<object, object> entry)
                    AddBooleanWarning(warnings, entry, $"prRisk.dimensions.analyzers.{name}.", "enabled", true);
            }
        }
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
        if (v is string s && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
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

    /// <summary>Load architecture section (matchMode, forbiddenDependencies).</summary>
    public static ArchitectureConfig LoadArchitecture(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new ArchitectureConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "architecture");
        if (section == null)
            return new ArchitectureConfig();
        var warnings = new List<string>();
        var mode = ReadArchitectureMatchMode(section, warnings);
        var list = GetList(section, "forbiddenDependencies");
        if (list == null || list.Count == 0)
            return new ArchitectureConfig { MatchMode = mode, Warnings = warnings };
        var rules = new List<ArchitectureRule>();
        foreach (var item in list)
        {
            if (ReadArchitectureRule(item) is { } rule)
                rules.Add(rule);
        }
        return new ArchitectureConfig { ForbiddenDependencies = rules, MatchMode = mode, Warnings = warnings };
    }

    /// <summary>The <c>architecture.matchMode</c> key: substring when absent or blank, and when not recognised, with a warning.</summary>
    private static ArchitectureMatchMode ReadArchitectureMatchMode(Dictionary<object, object> section, List<string> warnings)
    {
        var modeText = GetString(section, "matchMode");
        if (string.IsNullOrWhiteSpace(modeText))
            return ArchitectureMatchMode.Substring;
        if (string.Equals(modeText.Trim(), "imports", StringComparison.OrdinalIgnoreCase))
            return ArchitectureMatchMode.Imports;
        if (!string.Equals(modeText.Trim(), "substring", StringComparison.OrdinalIgnoreCase))
            warnings.Add($"architecture.matchMode: '{SanitiseForMessage(modeText)}' is not substring or imports; using substring");
        return ArchitectureMatchMode.Substring;
    }

    /// <summary>One entry of <c>architecture.forbiddenDependencies</c>, or null when it is not a map or lacks either end.</summary>
    private static ArchitectureRule? ReadArchitectureRule(object item)
    {
        if (item is not Dictionary<object, object> d)
            return null;
        var from = GetString(d, "fromPathPrefix") ?? GetString(d, "fromPrefix") ?? GetString(d, "from") ?? "";
        var to = GetString(d, "toPrefix") ?? GetString(d, "forbiddenTextPattern") ?? GetString(d, "to") ?? "";
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            return null;
        return new ArchitectureRule(from, to);
    }

    /// <summary>Load secretScan section (enabled, severity, patterns with an optional severity and description of their own, excludePaths).</summary>
    public static SecretScanConfig LoadSecretScan(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new SecretScanConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "secretScan");
        if (section == null)
            return new SecretScanConfig();
        var enabled = GetBool(section, "enabled", true);
        var severity = ReadSecretScanSeverity(section);
        var warnings = new List<string>();
        var patterns = ReadSecretPatterns(section, warnings);
        var excludePaths = PathExclusion.CleanGlobs(GetStringList(section, "excludePaths"), "secretScan.excludePaths", warnings);
        return new SecretScanConfig { Enabled = enabled, Severity = severity, Patterns = patterns, ExcludePaths = excludePaths, Warnings = warnings };
    }

    /// <summary><c>secretScan.severity</c>, parsed as an enum name or number, ignoring letter case; Blocker when absent or not parsed.</summary>
    private static Severity ReadSecretScanSeverity(Dictionary<object, object> section)
    {
        if (GetString(section, "severity") is { } sevStr && Enum.TryParse<Severity>(sevStr, ignoreCase: true, out var s))
            return s;
        return Severity.Blocker;
    }

    /// <summary>The entries of <c>secretScan.patterns</c>, in order: each map with an <c>id</c> and a <c>regex</c> is kept; any other entry is dropped.</summary>
    private static List<SecretPattern> ReadSecretPatterns(Dictionary<object, object> section, List<string> warnings)
    {
        var patterns = new List<SecretPattern>();
        var patternList = GetList(section, "patterns");
        if (patternList == null)
            return patterns;
        for (var i = 0; i < patternList.Count; i++)
        {
            if (patternList[i] is Dictionary<object, object> d && GetString(d, "id") is { } id && GetString(d, "regex") is { } regex)
                patterns.Add(new SecretPattern(id, regex, ReadSecretPatternSeverity(d, i, warnings), GetString(d, "description")));
        }
        return patterns;
    }

    /// <summary>The <c>severity</c> of pattern <paramref name="i"/>: null when absent, and when it is not a defined severity, with a warning, so the pattern uses <c>secretScan.severity</c>.</summary>
    private static Severity? ReadSecretPatternSeverity(Dictionary<object, object> d, int i, List<string> warnings)
    {
        if (GetString(d, "severity") is not { } patternSeverityText)
            return null;
        if (Enum.TryParse<Severity>(patternSeverityText, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            return parsed;
        warnings.Add($"secretScan.patterns[{i}].severity: '{SanitiseForMessage(patternSeverityText)}' is not Info, Minor, Major or Blocker; the pattern uses secretScan.severity");
        return null;
    }

    /// <summary>
    /// Load the <c>paths</c> section. <c>paths.exclude</c> is the list of globs that no check analyses (<see cref="PathExclusion"/>). A missing section or key gives
    /// <see cref="PathExclusion.DefaultExclude"/>; an explicit empty list excludes nothing; a value that is not a list gives the default and a warning.
    /// </summary>
    public static PathsConfig LoadPaths(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new PathsConfig();
        var section = GetSection(DeserializeRoot(policyPath), "paths");
        if (section == null || !section.ContainsKey("exclude"))
            return new PathsConfig();
        var warnings = new List<string>();
        var list = GetList(section, "exclude");
        if (list == null)
        {
            warnings.Add("paths.exclude: expected a list of globs; using the default list");
            return new PathsConfig { Warnings = warnings };
        }
        var globs = PathExclusion.CleanGlobs(list.Select(x => x?.ToString() ?? ""), "paths.exclude", warnings);
        return new PathsConfig { Exclude = globs, Warnings = warnings };
    }

    /// <summary>
    /// Load the changedLineCoverage section. A missing section or file gives the defaults (off). An unknown severity gives Major; a
    /// <c>minimumPercent</c> that is not a number from 0 to 100 gives 80; a <c>reports</c> or <c>exclude</c> value that is not a list gives
    /// its default. Each of these is described in <see cref="ChangedLineCoverageConfig.Warnings"/>.
    /// </summary>
    public static ChangedLineCoverageConfig LoadChangedLineCoverage(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new ChangedLineCoverageConfig();
        var section = GetSection(DeserializeRoot(policyPath), "changedLineCoverage");
        if (section == null)
            return new ChangedLineCoverageConfig();
        var warnings = new List<string>();
        return new ChangedLineCoverageConfig
        {
            Enabled = GetBool(section, "enabled", false),
            Severity = CoverageSeverity(section, warnings),
            MinimumPercent = CoverageMinimum(section, warnings),
            Reports = CoverageGlobs(section, "reports", ChangedLineCoverageConfig.DefaultReports, warnings),
            Exclude = CoverageGlobs(section, "exclude", Array.Empty<string>(), warnings),
            Warnings = warnings,
        };
    }

    private static Severity CoverageSeverity(Dictionary<object, object> section, List<string> warnings)
    {
        if (GetString(section, "severity") is not { } text)
            return Severity.Major;
        // By name only, as ReadHygieneSeverity does: a number such as "0" is not a severity name.
        if (Enum.GetNames<Severity>().FirstOrDefault(n => string.Equals(n, text.Trim(), StringComparison.OrdinalIgnoreCase)) is { } name)
            return Enum.Parse<Severity>(name);
        warnings.Add($"changedLineCoverage.severity: '{SanitiseForMessage(text)}' is not Info, Minor, Major or Blocker; using Major");
        return Severity.Major;
    }

    private static double CoverageMinimum(Dictionary<object, object> section, List<string> warnings)
    {
        if (!section.TryGetValue("minimumPercent", out var raw) || raw == null)
            return ChangedLineCoverageConfig.DefaultMinimumPercent;
        if (GetDouble(section, "minimumPercent") is { } value && value >= 0 && value <= 100)
            return value;
        warnings.Add($"changedLineCoverage.minimumPercent: '{SanitiseForMessage(raw.ToString() ?? "")}' is not a number from 0 to 100; using {ChangedLineCoverageConfig.DefaultMinimumPercent}");
        return ChangedLineCoverageConfig.DefaultMinimumPercent;
    }

    private static IReadOnlyList<string> CoverageGlobs(Dictionary<object, object> section, string key, IReadOnlyList<string> fallback, List<string> warnings)
    {
        if (!section.TryGetValue(key, out var raw) || raw == null)
            return fallback;
        var list = GetList(section, key);
        if (list == null)
        {
            warnings.Add($"changedLineCoverage.{key}: expected a list of globs; using the default");
            return fallback;
        }
        return PathExclusion.CleanGlobs(list.Select(x => x?.ToString() ?? ""), $"changedLineCoverage.{key}", warnings);
    }

    /// <summary>
    /// Load the dependencyReview section. A missing section or file gives the defaults (off). An unknown <c>severity</c> gives Major and an unknown
    /// <c>unknownLicenceSeverity</c> gives Info; a list key whose value is not a list gives an empty list. Each of these is described in
    /// <see cref="DependencyReviewConfig.Warnings"/>. Licence names and package names are trimmed, empty entries are dropped, and at most
    /// <see cref="DependencyReviewConfig.MaxListEntries"/> entries of each list are read.
    /// </summary>
    public static DependencyReviewConfig LoadDependencyReview(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new DependencyReviewConfig();
        var section = GetSection(DeserializeRoot(policyPath), "dependencyReview");
        if (section == null)
            return new DependencyReviewConfig();
        var warnings = new List<string>();
        var exclude = DependencyReviewList(section, "exclude", warnings);
        return new DependencyReviewConfig
        {
            Enabled = GetBool(section, "enabled", false),
            Severity = DependencyReviewSeverity(section, "severity", Severity.Major, warnings),
            UnknownLicenceSeverity = DependencyReviewSeverity(section, "unknownLicenceSeverity", Severity.Info, warnings),
            AllowedLicences = DependencyReviewList(section, "allowedLicences", warnings),
            DeniedLicences = DependencyReviewList(section, "deniedLicences", warnings),
            DeniedPackages = DependencyReviewList(section, "deniedPackages", warnings),
            Exclude = PathExclusion.CleanGlobs(exclude, "dependencyReview.exclude", warnings),
            Warnings = warnings,
        };
    }

    /// <summary>
    /// Load the aiInventory section. A missing section or file gives the defaults (off). An <c>exclude</c> value that is not a list gives an empty list,
    /// and globs that cannot be used are dropped; each is described in <see cref="AiInventoryConfig.Warnings"/>.
    /// </summary>
    public static AiInventoryConfig LoadAiInventory(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new AiInventoryConfig();
        var section = GetSection(DeserializeRoot(policyPath), "aiInventory");
        if (section == null)
            return new AiInventoryConfig();
        var warnings = new List<string>();
        var exclude = new List<string>();
        if (section.TryGetValue("exclude", out var raw) && raw != null)
        {
            if (GetList(section, "exclude") is { } list)
                exclude.AddRange(list.Select(x => x?.ToString()?.Trim() ?? "").Where(x => x.Length > 0));
            else
                warnings.Add("aiInventory.exclude: expected a list; using an empty list");
        }
        return new AiInventoryConfig
        {
            Enabled = GetBool(section, "enabled", false),
            Exclude = PathExclusion.CleanGlobs(exclude, "aiInventory.exclude", warnings),
            Warnings = warnings,
        };
    }

    /// <summary>
    /// Load the portability section. A missing section or file gives the defaults (off). A <c>platforms</c> name other than linux, windows or macos is
    /// ignored, one platform alone turns nothing on, and an <c>exclude</c> or <c>platforms</c> value that is not a list gives an empty list; each is
    /// described in <see cref="PortabilityConfig.Warnings"/>.
    /// </summary>
    public static PortabilityConfig LoadPortability(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new PortabilityConfig();
        var section = GetSection(DeserializeRoot(policyPath), "portability");
        if (section == null)
            return new PortabilityConfig();
        var warnings = new List<string>();
        var platforms = PortabilityPlatforms(section, warnings);
        var exclude = PortabilityList(section, "exclude", warnings);
        return new PortabilityConfig
        {
            Platforms = platforms,
            Exclude = PathExclusion.CleanGlobs(exclude, "portability.exclude", warnings),
            Warnings = warnings,
        };
    }

    private static List<string> PortabilityPlatforms(Dictionary<object, object> section, List<string> warnings)
    {
        var platforms = new List<string>();
        foreach (var name in PortabilityList(section, "platforms", warnings))
        {
            var known = name.ToLowerInvariant();
            if (!PortabilityConfig.KnownPlatforms.Contains(known))
                warnings.Add($"portability.platforms: '{SanitiseForMessage(name)}' is not linux, windows or macos; it is ignored");
            else if (!platforms.Contains(known))
                platforms.Add(known);
        }
        if (platforms.Count == 1)
            warnings.Add($"portability.platforms: names one platform ({platforms[0]}); the check compares two or more, so it is off");
        return platforms;
    }

    private static List<string> PortabilityList(Dictionary<object, object> section, string key, List<string> warnings)
    {
        if (!section.TryGetValue(key, out var raw) || raw == null)
            return [];
        if (GetList(section, key) is { } list)
            return list.Select(x => x?.ToString()?.Trim() ?? "").Where(x => x.Length > 0).ToList();
        warnings.Add($"portability.{key}: expected a list; using an empty list");
        return [];
    }

    private static Severity DependencyReviewSeverity(Dictionary<object, object> section, string key, Severity fallback, List<string> warnings)
    {
        if (GetString(section, key) is not { } text)
            return fallback;
        // By name only: Enum.TryParse would also take a number such as "3".
        if (Enum.GetNames<Severity>().FirstOrDefault(n => string.Equals(n, text.Trim(), StringComparison.OrdinalIgnoreCase)) is { } name)
            return Enum.Parse<Severity>(name);
        warnings.Add($"dependencyReview.{key}: '{SanitiseForMessage(text)}' is not Info, Minor, Major or Blocker; using {fallback}");
        return fallback;
    }

    private static IReadOnlyList<string> DependencyReviewList(Dictionary<object, object> section, string key, List<string> warnings)
    {
        if (!section.TryGetValue(key, out var raw) || raw == null)
            return Array.Empty<string>();
        var list = GetList(section, key);
        if (list == null)
        {
            warnings.Add($"dependencyReview.{key}: expected a list; using an empty list");
            return Array.Empty<string>();
        }
        var cleaned = list.Select(x => x?.ToString()?.Trim() ?? "").Where(x => x.Length > 0).ToList();
        if (cleaned.Count > DependencyReviewConfig.MaxListEntries)
        {
            warnings.Add($"dependencyReview.{key}: more than {DependencyReviewConfig.MaxListEntries} entries; only the first {DependencyReviewConfig.MaxListEntries} are read");
            cleaned = cleaned.Take(DependencyReviewConfig.MaxListEntries).ToList();
        }
        return cleaned;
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
        var enabled = GetBool(section, "enabled", false);
        var watch = GetStringList(section, "watchPathPrefixes");
        var test = GetStringList(section, "testPathPrefixes");
        var regexes = GetStringList(section, "testFileNameRegexes");
        var stacks = GetStringList(section, "stacks");
        return new TestExpectationConfig { Enabled = enabled, Stacks = stacks, WatchPathPrefixes = watch, TestPathPrefixes = test, TestFileNameRegexes = regexes };
    }

    /// <summary>Load the actionPinning section. A missing section or file gives the defaults (off); a severity that is not one of the names Info, Minor, Major or Blocker (a number such as 3 included) gives Major.</summary>
    public static ActionPinningConfig LoadActionPinning(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new ActionPinningConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "actionPinning");
        if (section == null)
            return new ActionPinningConfig();
        // Matched by name only, as report.annotations.minSeverity is: Enum.TryParse would also take a number such as "3".
        var severity = Severity.Major;
        if (GetString(section, "severity") is { } sevText
            && Enum.GetNames<Severity>().FirstOrDefault(n => string.Equals(n, sevText.Trim(), StringComparison.OrdinalIgnoreCase)) is { } name)
            severity = Enum.Parse<Severity>(name);
        return new ActionPinningConfig
        {
            Enabled = GetBool(section, "enabled", false),
            Severity = severity,
            AllowedOwners = GetStringList(section, "allowedOwners"),
            HonourLockfile = GetBool(section, "honourLockfile", true),
        };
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

        var config = WithPrRiskPaths(WithPrRiskFunctionLimits(ReadPrRiskTotals(section), section), section);
        return config with
        {
            DimensionAnalyzersEnabled = ReadPrRiskAnalyzers(section),
            Weights = ReadPrRiskWeights(section)
        };
    }

    /// <summary>The <c>prRisk</c> switch, the pull request size and total limits, and the time budget (<see cref="LoadPrRisk"/>).</summary>
    private static PrRiskConfig ReadPrRiskTotals(Dictionary<object, object> section) => new()
    {
        Enabled = GetBool(section, "enabled", true),
        WarnIfChangedFilesOver = GetInt(section, "warnIfChangedFilesOver") ?? 50,
        WarnIfDiffLinesOver = GetInt(section, "warnIfDiffLinesOver") ?? 1500,
        WarnIfDeletesUnderPaths = GetStringList(section, "warnIfDeletesUnderPaths"),
        WarnIfComponentComplexityOver = GetInt(section, "warnIfComponentComplexityOver") ?? 20,
        WarnIfConditionalLogicOver = GetInt(section, "warnIfConditionalLogicOver") ?? 20,
        WarnIfBranchingLogicOver = GetInt(section, "warnIfBranchingLogicOver") ?? 10,
        WarnIfCyclomaticComplexityOver = GetInt(section, "warnIfCyclomaticComplexityOver") ?? 30,
        WarnIfDataApiDependencyFilesOver = GetInt(section, "warnIfDataApiDependencyFilesOver") ?? 3,
        WarnIfRiskScoreOver = GetInt(section, "warnIfRiskScoreOver") ?? 70,
        TimeBudgetSeconds = GetInt(section, "timeBudgetSeconds") ?? 25
    };

    /// <summary>The per-function limits of <c>prRisk</c> (<see cref="LoadPrRisk"/>).</summary>
    private static PrRiskConfig WithPrRiskFunctionLimits(PrRiskConfig config, Dictionary<object, object> section) => config with
    {
        WarnIfFunctionCyclomaticOver = GetInt(section, "warnIfFunctionCyclomaticOver") ?? 15,
        WarnIfFunctionCognitiveOver = GetInt(section, "warnIfFunctionCognitiveOver") ?? 15,
        WarnIfFunctionConditionalOver = GetInt(section, "warnIfFunctionConditionalOver") ?? 15,
        WarnIfFunctionBranchingOver = GetInt(section, "warnIfFunctionBranchingOver") ?? 15
    };

    /// <summary>The path indicators of <c>prRisk</c>, each list with its built-in default when it is empty, and the critical path prefixes (<see cref="LoadPrRisk"/>).</summary>
    private static PrRiskConfig WithPrRiskPaths(PrRiskConfig config, Dictionary<object, object> section)
    {
        var componentPathIndicators = GetStringList(section, "componentPathIndicators");
        var testPathIndicators = GetStringList(section, "testPathIndicators");
        var apiPathIndicators = GetStringList(section, "apiPathIndicators");
        return config with
        {
            ComponentPathIndicators = componentPathIndicators.Count > 0 ? componentPathIndicators : new[] { ".tsx", ".jsx", ".vue", ".svelte", "components" },
            TestPathIndicators = testPathIndicators.Count > 0 ? testPathIndicators : new[] { "test", "tests", "spec", "__tests__" },
            ApiPathIndicators = apiPathIndicators.Count > 0 ? apiPathIndicators : new[] { "api", "client", "controller", "endpoint", "contract", "swagger", "openapi" },
            CriticalPathPrefixes = GetStringList(section, "criticalPathPrefixes")
        };
    }

    /// <summary><c>prRisk.dimensions.analyzers</c>: analyser name to enabled; an entry that is not a map is enabled (<see cref="LoadPrRisk"/>).</summary>
    private static Dictionary<string, bool> ReadPrRiskAnalyzers(Dictionary<object, object> section)
    {
        var dimensionAnalyzersEnabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (section.TryGetValue("dimensions", out var dimensionsObj) && dimensionsObj is Dictionary<object, object> dimensionsSection
            && dimensionsSection.TryGetValue("analyzers", out var analyzersObj) && analyzersObj is Dictionary<object, object> analyzersMap)
        {
            foreach (var kv in analyzersMap)
            {
                var name = kv.Key?.ToString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                var entry = kv.Value as Dictionary<object, object>;
                var on = entry == null || GetBool(entry, "enabled", true);
                dimensionAnalyzersEnabled[name] = on;
            }
        }
        return dimensionAnalyzersEnabled;
    }

    /// <summary><c>prRisk.weights</c>, each missing or unreadable weight its default (<see cref="LoadPrRisk"/>).</summary>
    private static PrRiskDimensionWeights ReadPrRiskWeights(Dictionary<object, object> section)
    {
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
        return weights;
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
                enabled = GetBool(pluginEntry, "enabled", true);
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
            if (kv.Value is Dictionary<object, object> pluginEntry && IsAdvisoryOnlyEntry(name, pluginEntry))
                result.Add(name);
        }
        return result;
    }

    /// <summary>True for an AI plugin whatever its <c>advisoryOnly</c> value, and otherwise only for a recognised true spelling of <c>advisoryOnly</c>.</summary>
    private static bool IsAdvisoryOnlyEntry(string name, Dictionary<object, object> pluginEntry)
    {
        var aoValue = ParseBool(GetString(pluginEntry, "advisoryOnly"), false, out var aoRecognised);
        if (AIPluginNames.IsAIPlugin(name))
            return true;
        return aoRecognised && aoValue;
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
            var aoValue = ParseBool(GetString(entry, "advisoryOnly"), true, out var aoRecognised);
            if (aoRecognised && !aoValue)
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
    /// a missing file, section or key means true, and an unrecognised value means false so that a misspelt switch
    /// never leaves markers active. The setting is a separate section because <c>suppressions</c> is a list.
    /// </summary>
    public static bool LoadInlineSuppressionsEnabled(string policyPath)
    {
        if (!File.Exists(policyPath))
            return true;
        var section = GetSection(DeserializeRoot(policyPath), "inlineSuppressions");
        if (section == null)
            return true;
        if (GetString(section, "enabled") == null)
            return true;
        return GetBool(section, "enabled", false);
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
        var enabled = GetBool(section, "enabled", false);
        var deployment = GetString(section, "model") ?? GetString(section, "deployment") ?? AIConfig.DefaultModel;
        var provider = GetString(section, "provider")?.Trim().ToLowerInvariant();
        var baseUrl = GetString(section, "baseUrl")?.Trim();
        var timeoutSeconds = GetInt(section, "timeoutSeconds") is { } rawTimeout ? LimitTimeoutSeconds(rawTimeout) : 60;
        var maxTokens = GetInt(section, "maxTokens") ?? 4096;
        var budget = 0.10m;
        if (GetString(section, "costBudgetPerRun") is { } budgetStr && decimal.TryParse(budgetStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var b))
            budget = b;
        var promptVersion = GetString(section, "promptVersion") ?? "v1";
        var systemPrompt = GetString(section, "systemPrompt");
        var systemPromptOverrides = GetStringDictionary(section, "systemPromptOverrides");
        var minConfidence = ClampConfidence(GetDouble(section, "minConfidence"));
        var currency = GetString(section, "costCurrency");
        var governanceInvalid = new List<string>();
        var allowedHosts = ReadGovernanceList(section, "allowedHosts", name => name, governanceInvalid);
        var allowedProviders = ReadGovernanceList(section, "allowedProviders", name => name.ToLowerInvariant(), governanceInvalid);
        var allowedModels = ReadGovernanceList(section, "allowedModels", name => name, governanceInvalid);
        var maxCostPerRun = ReadCostCap(section, governanceInvalid);
        return new AIConfig
        {
            Enabled = enabled,
            Deployment = deployment,
            Provider = string.IsNullOrEmpty(provider) ? "azure-openai" : provider,
            BaseUrl = string.IsNullOrEmpty(baseUrl) ? null : baseUrl,
            AllowPrivateNetwork = GetBool(section, "allowPrivateNetwork", false),
            AllowedHosts = allowedHosts,
            AllowedProviders = allowedProviders,
            AllowedModels = allowedModels,
            Fallback = ReadFallback(section, out _, out _),
            MaxCostPerRun = maxCostPerRun,
            GovernanceInvalid = governanceInvalid,
            ResponseFormat = AiResponseFormats.Normalise(GetString(section, "responseFormat")),
            TimeoutSeconds = timeoutSeconds,
            MaxTokens = maxTokens,
            CostBudgetPerRun = budget,
            PromptVersion = promptVersion,
            SystemPrompt = systemPrompt,
            SystemPromptOverrides = systemPromptOverrides,
            PathNotes = ReadPathNotes(section, out _),
            MinConfidence = minConfidence,
            CostPerMillionInputTokens = GetRate(section, "costPerMillionInputTokens"),
            CostPerMillionOutputTokens = GetRate(section, "costPerMillionOutputTokens"),
            CostCurrency = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant()
        };
    }

    /// <summary>
    /// The entries of <c>ai.fallback</c>: maps with a <c>provider</c> and a <c>model</c> (both required) and an optional <c>baseUrl</c>. A list entry that is not a map, or lacks a provider or a model,
    /// is left out and counted in <paramref name="invalid"/>; entries after the <see cref="AIConfig.MaxFallbackEntries"/>th valid one are left out and counted in <paramref name="ignored"/>.
    /// </summary>
    private static IReadOnlyList<AiFallbackEntry> ReadFallback(Dictionary<object, object> section, out int invalid, out int ignored)
    {
        invalid = 0;
        ignored = 0;
        var entries = new List<AiFallbackEntry>();
        var list = GetList(section, "fallback");
        if (list == null)
            return entries;
        foreach (var item in list)
        {
            if (item is not Dictionary<object, object> d)
            {
                invalid++;
                continue;
            }

            var provider = GetString(d, "provider")?.Trim().ToLowerInvariant();
            var model = GetString(d, "model")?.Trim();
            if (string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(model))
            {
                invalid++;
                continue;
            }

            if (entries.Count >= AIConfig.MaxFallbackEntries)
            {
                ignored++;
                continue;
            }

            var baseUrl = GetString(d, "baseUrl")?.Trim();
            entries.Add(new AiFallbackEntry(provider, model, string.IsNullOrEmpty(baseUrl) ? null : baseUrl));
        }

        return entries;
    }

    /// <summary>
    /// The entries of <c>ai.pathNotes</c>: maps with a <c>path</c> glob and a <c>note</c>, both required and not blank. An entry that is not a map, or lacks either,
    /// is left out and counted in <paramref name="invalid"/>. The limits on how many notes and how much text reach the prompt are applied per run by <see cref="AiPathNotes"/>.
    /// </summary>
    private static IReadOnlyList<AiPathNote> ReadPathNotes(Dictionary<object, object> section, out int invalid)
    {
        invalid = 0;
        var notes = new List<AiPathNote>();
        var list = GetList(section, "pathNotes");
        if (list == null)
            return notes;
        foreach (var item in list)
        {
            // Only text counts: a list or a map under path or note is not a note.
            var map = item as Dictionary<object, object>;
            var path = map != null && map.TryGetValue("path", out var p) && p is string pathText ? pathText.Trim() : null;
            var note = map != null && map.TryGetValue("note", out var n) && n is string noteText ? noteText.Trim() : null;
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(note))
            {
                invalid++;
                continue;
            }

            notes.Add(new AiPathNote(path, note));
        }

        return notes;
    }

    /// <summary>
    /// A governance list (<c>ai.allowedProviders</c>, <c>ai.allowedModels</c>, <c>ai.allowedHosts</c>). A missing or null key and an empty list are no restriction (an empty list). Anything that
    /// cannot be read as a list of names is added to <paramref name="invalid"/> as <c>ai.&lt;key&gt;</c> and read as empty: a value that is not a list (text, a number, a map), a list with no usable entry
    /// (every entry blank) and a list with an entry that is a list or a map. The caller refuses the AI call for an invalid key; it never treats it as no restriction.
    /// </summary>
    private static IReadOnlyList<string> ReadGovernanceList(Dictionary<object, object> section, string key, Func<string, string> normalise, List<string> invalid)
    {
        if (!section.TryGetValue(key, out var value) || value == null)
            return Array.Empty<string>();

        if (value is not IEnumerable<object> sequence)
        {
            invalid.Add($"ai.{key}");
            return Array.Empty<string>();
        }

        var items = sequence.ToList();
        if (items.Count == 0)
            return Array.Empty<string>();

        var names = new List<string>();
        var malformed = false;
        foreach (var item in items)
        {
            switch (item)
            {
                case null:
                    break;
                case Dictionary<object, object>:
                case IEnumerable<object>:
                    malformed = true;
                    break;
                default:
                    var text = item.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(text))
                        names.Add(normalise(text));
                    break;
            }
        }

        if (malformed || names.Count == 0)
        {
            invalid.Add($"ai.{key}");
            return Array.Empty<string>();
        }

        return names;
    }

    /// <summary>
    /// <c>ai.maxCostPerRun</c>: a number of at least 0. A missing or null key is no cap (null). A value that is not a number, or is negative, is added to <paramref name="invalid"/> and read as no
    /// cap; the caller refuses the AI call for it, so a cap that cannot be read never lets a run spend without a limit.
    /// </summary>
    private static decimal? ReadCostCap(Dictionary<object, object> section, List<string> invalid)
    {
        if (!section.TryGetValue("maxCostPerRun", out var value) || value == null)
            return null;

        if (value is not Dictionary<object, object> && value is not IEnumerable<object>
            && value.ToString() is { } text
            && decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var cap)
            && cap >= 0)
            return cap;

        invalid.Add("ai.maxCostPerRun");
        return null;
    }

    private const int DefaultAiTimeoutSeconds = 60;
    private const int MaxAiTimeoutSeconds = 600;

    /// <summary><c>ai.timeoutSeconds</c> in effect: 1 to 600; zero or less is the default of 60; a larger value is 600.</summary>
    private static int LimitTimeoutSeconds(int value) =>
        value <= 0 ? DefaultAiTimeoutSeconds : Math.Min(value, MaxAiTimeoutSeconds);

    /// <summary>A confidence threshold limited to 0 to 1; a missing or non-numeric value is 0.</summary>
    private static double ClampConfidence(double? value)
    {
        if (value is not { } v || double.IsNaN(v))
            return 0;
        return Math.Min(1, Math.Max(0, v));
    }

    /// <summary>A price per million tokens; a missing, non-numeric or negative value is null (no rate).</summary>
    private static decimal? GetRate(Dictionary<object, object> section, string key)
    {
        if (GetString(section, key) is { } text
            && decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rate)
            && rate >= 0)
            return rate;
        return null;
    }

    /// <summary>
    /// Notes on <c>ai.minConfidence</c> and the cost rates that the loader corrects or cannot use: a threshold outside 0 to 1 is
    /// limited to that range, a negative rate is ignored, and one rate without the other records no estimated cost. A value that is
    /// not a number is reported by <see cref="PolicyValidator"/>.
    /// </summary>
    public static IReadOnlyList<string> GetAIConfigWarnings(string policyPath)
    {
        var warnings = new List<string>();
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return warnings;
        var section = GetSection(DeserializeRoot(policyPath), "ai");
        if (section == null)
            return warnings;

        AddAiValueWarnings(section, warnings);
        AddNegativeRateWarnings(section, warnings);
        AddAiEntryWarnings(section, warnings);

        var input = GetRate(section, "costPerMillionInputTokens");
        var output = GetRate(section, "costPerMillionOutputTokens");
        if (input.HasValue != output.HasValue)
            warnings.Add("ai: set both costPerMillionInputTokens and costPerMillionOutputTokens to record an estimated cost; no cost is recorded");

        if (AsMap(section, "autofix") is { } autofix)
            AddAutofixWarnings(autofix, warnings);
        return warnings;
    }

    /// <summary>The notes on <c>ai.minConfidence</c>, <c>ai.timeoutSeconds</c> and <c>ai.responseFormat</c> (<see cref="GetAIConfigWarnings"/>).</summary>
    private static void AddAiValueWarnings(Dictionary<object, object> section, List<string> warnings)
    {
        if (GetDouble(section, "minConfidence") is { } min && !double.IsNaN(min) && (min < 0 || min > 1))
            warnings.Add($"ai.minConfidence: '{SanitiseForMessage(GetString(section, "minConfidence"))}' is outside 0 to 1; using {ClampConfidence(min).ToString(System.Globalization.CultureInfo.InvariantCulture)}");

        if (GetInt(section, "timeoutSeconds") is { } timeout && (timeout < 1 || timeout > MaxAiTimeoutSeconds))
            warnings.Add($"ai.timeoutSeconds: {timeout.ToString(System.Globalization.CultureInfo.InvariantCulture)} is outside 1 to {MaxAiTimeoutSeconds}; using {LimitTimeoutSeconds(timeout).ToString(System.Globalization.CultureInfo.InvariantCulture)}");

        if (GetString(section, "responseFormat") is { } format && !AiResponseFormats.IsKnown(format.Trim().ToLowerInvariant()))
            warnings.Add($"ai.responseFormat: '{SanitiseForMessage(format)}' is not json-schema, json-object or none; using json-object");
    }

    /// <summary>The notes on a negative cost rate (<see cref="GetAIConfigWarnings"/>).</summary>
    private static void AddNegativeRateWarnings(Dictionary<object, object> section, List<string> warnings)
    {
        foreach (var key in new[] { "costPerMillionInputTokens", "costPerMillionOutputTokens" })
        {
            if (GetString(section, key) is { } text
                && decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rate)
                && rate < 0)
                warnings.Add($"ai.{key}: '{SanitiseForMessage(text)}' is negative; ignored");
        }
    }

    /// <summary>The notes on the entries of <c>ai.fallback</c> and <c>ai.pathNotes</c> that are left out (<see cref="GetAIConfigWarnings"/>).</summary>
    private static void AddAiEntryWarnings(Dictionary<object, object> section, List<string> warnings)
    {
        ReadFallback(section, out var invalidFallback, out var ignoredFallback);
        if (invalidFallback > 0)
            warnings.Add($"ai.fallback: {invalidFallback.ToString(System.Globalization.CultureInfo.InvariantCulture)} entr{(invalidFallback == 1 ? "y needs" : "ies need")} a provider and a model; {(invalidFallback == 1 ? "it is" : "they are")} ignored");
        if (ignoredFallback > 0)
            warnings.Add($"ai.fallback: only the first {AIConfig.MaxFallbackEntries.ToString(System.Globalization.CultureInfo.InvariantCulture)} entries are used; {ignoredFallback.ToString(System.Globalization.CultureInfo.InvariantCulture)} ignored");

        ReadPathNotes(section, out var invalidNotes);
        if (invalidNotes > 0)
            warnings.Add($"ai.pathNotes: {invalidNotes.ToString(System.Globalization.CultureInfo.InvariantCulture)} entr{(invalidNotes == 1 ? "y needs" : "ies need")} a path and a note; {(invalidNotes == 1 ? "it is" : "they are")} ignored");
    }

    /// <summary>The notes on the caps of <c>ai.autofix</c> and on a <c>ciFiles</c> list that turns the protection off (<see cref="GetAIConfigWarnings"/>).</summary>
    private static void AddAutofixWarnings(Dictionary<object, object> autofix, List<string> warnings)
    {
        AddAutofixLimitWarning(autofix, warnings, "maxFiles", 1, AutofixConfig.HardMaxFiles);
        AddAutofixLimitWarning(autofix, warnings, "maxChangedLines", 1, AutofixConfig.HardMaxChangedLines);
        AddAutofixLimitWarning(autofix, warnings, "lineWindow", 0, AutofixConfig.HardMaxLineWindow);
        if (GetBool(autofix, "enabled", false) && GetList(autofix, "ciFiles") is { } ciFiles && GetStringList(autofix, "ciFiles").Count == 0)
            warnings.Add(ciFiles.Count == 0
                ? "ai.autofix.ciFiles: an empty list turns off the protection of files that a build, test or CI step runs, so an AI fix may change them; remove the key to keep the built-in list"
                : "ai.autofix.ciFiles: the list holds only blank entries, which turns off the protection of files that a build, test or CI step runs; remove the key to keep the built-in list");
    }

    /// <summary>The note on one cap of <c>ai.autofix</c> that is outside <paramref name="low"/> to <paramref name="high"/> (<see cref="GetAIConfigWarnings"/>).</summary>
    private static void AddAutofixLimitWarning(Dictionary<object, object> autofix, List<string> warnings, string key, int low, int high)
    {
        if (GetInt(autofix, key) is { } value && (value < low || value > high))
            warnings.Add($"ai.autofix.{key}: {value.ToString(System.Globalization.CultureInfo.InvariantCulture)} is outside {low} to {high}; using {Math.Clamp(value, low, high).ToString(System.Globalization.CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// Load <c>ai.autofix</c> (<see cref="AutofixConfig"/>). A missing section, a missing key or a value that is not a whole number gives the default; a cap outside
    /// its range is kept within it (see <see cref="GetAIConfigWarnings"/> for the notes). <c>enabled</c> is false unless it is a recognised true value. A
    /// <c>ciFiles</c> value that is not a list keeps the built-in list, so an unreadable value never turns the protection off.
    /// </summary>
    public static AutofixConfig LoadAutofix(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new AutofixConfig();
        var section = GetSection(DeserializeRoot(policyPath), "ai");
        if (section == null || AsMap(section, "autofix") is not { } autofix)
            return new AutofixConfig();
        return new AutofixConfig
        {
            Enabled = GetBool(autofix, "enabled", false),
            MaxFiles = Math.Clamp(GetInt(autofix, "maxFiles") ?? AutofixConfig.DefaultMaxFiles, 1, AutofixConfig.HardMaxFiles),
            MaxChangedLines = Math.Clamp(GetInt(autofix, "maxChangedLines") ?? AutofixConfig.DefaultMaxChangedLines, 1, AutofixConfig.HardMaxChangedLines),
            LineWindow = Math.Clamp(GetInt(autofix, "lineWindow") ?? AutofixConfig.DefaultLineWindow, 0, AutofixConfig.HardMaxLineWindow),
            CiFiles = GetList(autofix, "ciFiles") != null ? GetStringList(autofix, "ciFiles") : null
        };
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
        var enabled = GetBool(section, "enabled", false);
        var containerName = GetString(section, "containerName") ?? "eip-findings";
        return new PersistenceConfig { Enabled = enabled, ContainerName = containerName };
    }

    /// <summary>Load cross-repo and architecture drift configuration. A <c>repositories</c> key is not read; <see cref="PolicyValidator"/> reports it.</summary>
    public static CrossRepoConfig LoadCrossRepo(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new CrossRepoConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "crossRepo");
        if (section == null)
            return new CrossRepoConfig();
        var enabled = GetBool(section, "enabled", false);

        var crossings = new List<CrossRepoForbiddenCrossing>();
        var crossingList = GetList(section, "forbiddenCrossings");
        if (crossingList != null)
        {
            foreach (var item in crossingList)
            {
                if (ReadForbiddenCrossing(item) is { } crossing)
                    crossings.Add(crossing);
            }
        }

        return new CrossRepoConfig { Enabled = enabled, ForbiddenCrossings = crossings };
    }

    /// <summary>One entry of <c>crossRepo.forbiddenCrossings</c>, or null when it is not a map or lacks a layer or prefix at either end.</summary>
    private static CrossRepoForbiddenCrossing? ReadForbiddenCrossing(object item)
    {
        if (item is not Dictionary<object, object> d)
            return null;
        var fromLayer = GetString(d, "fromLayer");
        var toLayer = GetString(d, "toLayer");
        var fromPrefix = GetString(d, "fromPrefix");
        var toPrefix = GetString(d, "toPrefix");
        if (string.IsNullOrWhiteSpace(fromLayer) && string.IsNullOrWhiteSpace(fromPrefix))
            return null;
        if (string.IsNullOrWhiteSpace(toLayer) && string.IsNullOrWhiteSpace(toPrefix))
            return null;
        return new CrossRepoForbiddenCrossing(fromLayer, toLayer, fromPrefix, toPrefix);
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
        var enabled = GetBool(section, "enabled", false);
        var workItemLinkCheckEnabled = GetBool(section, "workItemLinkCheckEnabled", true);
        var workItemRequireRef = GetBool(section, "workItemRequireRef", false);
        var workItemBaseUrl = GetString(section, "workItemBaseUrl");
        var fetchFullContext = GetBool(section, "fetchFullContext", false);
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

    /// <summary>
    /// Loads the <c>prHygiene</c> section: the <c>title</c>, <c>description</c> and <c>linkedWorkItem</c> rules about the pull request itself.
    /// Each rule is off unless its <c>mode</c> is <c>warning</c> or <c>error</c>, or, without <c>mode</c>, its <c>enabled</c> is true
    /// (<see cref="ReadHygieneMode"/>), so a missing file, section or rule gives a config with every rule off and no warnings.
    /// A value that cannot be used (a <c>minLength</c> that is not a whole number from 0 to <see cref="PrHygieneLimits.MaxMinLength"/>, an unknown severity,
    /// a pattern that is missing, too long or not valid, a required line that is empty or too long, too many entries) is reported in
    /// <see cref="PrHygieneConfig.Warnings"/> and the default is used, or the entry is skipped; the rule still runs.
    /// </summary>
    public static PrHygieneConfig LoadPrHygiene(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new PrHygieneConfig();
        var section = GetSection(DeserializeRoot(policyPath), "prHygiene");
        if (section == null)
            return new PrHygieneConfig();

        var warnings = new List<string>();
        var title = ReadTitle(section, warnings);
        var description = ReadDescription(section, warnings);
        var linked = ReadLinkedWorkItem(section, warnings);
        var linkedIssue = ReadLinkedIssue(section, warnings);

        var scope = new PrScopeRule();
        if (AsMap(section, "scope") is { } sc && ReadHygieneMode(sc, "prHygiene.scope", warnings) is (true, var scopeMode))
            scope = ReadScopeRule(sc, scopeMode, warnings);

        var docstrings = ReadDocstrings(section, warnings);

        var overrides = AsMap(section, "overrides") is { } ov ? ReadOverridesRule(ov, warnings) : new PrOverridesRule();

        return new PrHygieneConfig { Title = title, Description = description, LinkedWorkItem = linked, LinkedIssue = linkedIssue, Scope = scope, Docstrings = docstrings, Overrides = overrides, Warnings = warnings };
    }

    /// <summary>The <c>prHygiene.title</c> rule of the section: off when the key is absent or its mode leaves it off.</summary>
    private static PrTitleRule ReadTitle(Dictionary<object, object> section, List<string> warnings)
    {
        if (AsMap(section, "title") is not { } t || ReadHygieneMode(t, "prHygiene.title", warnings) is not (true, var titleMode))
            return new PrTitleRule();
        Regex? pattern = null;
        if (GetString(t, "pattern") is { } patternText && patternText.Length > 0)
            pattern = ReadHygienePattern(patternText, "prHygiene.title.pattern", warnings);
        return new PrTitleRule
        {
            Enabled = true,
            Mode = titleMode,
            MinLength = ReadMinLength(t, "prHygiene.title", PrHygieneLimits.DefaultTitleMinLength, warnings),
            Pattern = pattern,
            Severity = ReadHygieneSeverity(t, "prHygiene.title", warnings)
        };
    }

    /// <summary>The <c>prHygiene.description</c> rule of the section: off when the key is absent or its mode leaves it off.</summary>
    private static PrDescriptionRule ReadDescription(Dictionary<object, object> section, List<string> warnings)
    {
        if (AsMap(section, "description") is not { } d || ReadHygieneMode(d, "prHygiene.description", warnings) is not (true, var descriptionMode))
            return new PrDescriptionRule();
        var lines = ReadRequiredLines(d, warnings);
        return new PrDescriptionRule
        {
            Enabled = true,
            Mode = descriptionMode,
            MinLength = ReadMinLength(d, "prHygiene.description", PrHygieneLimits.DefaultDescriptionMinLength, warnings),
            RequiredLines = lines,
            Template = ReadDescriptionTemplate(d, warnings),
            Severity = ReadHygieneSeverity(d, "prHygiene.description", warnings)
        };
    }

    /// <summary>
    /// <c>prHygiene.description.requiredLines</c>: at most <see cref="PrHygieneLimits.MaxRequiredLines"/> lines, each with unsafe characters removed and trimmed;
    /// an empty line or one longer than <see cref="PrHygieneLimits.MaxRequiredLineLength"/> is a note and is skipped.
    /// </summary>
    private static List<string> ReadRequiredLines(Dictionary<object, object> d, List<string> warnings)
    {
        var lines = new List<string>();
        var raw = GetList(d, "requiredLines") ?? new List<object>();
        for (var i = 0; i < raw.Count; i++)
        {
            if (i >= PrHygieneLimits.MaxRequiredLines)
            {
                warnings.Add($"prHygiene.description.requiredLines: more than {PrHygieneLimits.MaxRequiredLines} lines; the lines from number {PrHygieneLimits.MaxRequiredLines + 1} onward are ignored");
                break;
            }
            var line = TextNormaliser.StripUnsafeCharacters(raw[i]?.ToString()).Trim();
            if (line.Length == 0)
                warnings.Add($"prHygiene.description.requiredLines[{i}]: empty; ignored");
            else if (line.Length > PrHygieneLimits.MaxRequiredLineLength)
                warnings.Add($"prHygiene.description.requiredLines[{i}]: longer than {PrHygieneLimits.MaxRequiredLineLength} characters; ignored");
            else
                lines.Add(line);
        }
        return lines;
    }

    /// <summary>The <c>prHygiene.linkedWorkItem</c> rule of the section: off when the key is absent or its mode leaves it off.</summary>
    private static PrLinkedWorkItemRule ReadLinkedWorkItem(Dictionary<object, object> section, List<string> warnings)
    {
        if (AsMap(section, "linkedWorkItem") is not { } w || ReadHygieneMode(w, "prHygiene.linkedWorkItem", warnings) is not (true, var linkedMode))
            return new PrLinkedWorkItemRule();
        var patterns = ReadWorkItemPatterns(w, warnings);
        return new PrLinkedWorkItemRule
        {
            Enabled = true,
            Mode = linkedMode,
            Patterns = patterns,
            Severity = ReadHygieneSeverity(w, "prHygiene.linkedWorkItem", warnings)
        };
    }

    /// <summary><c>prHygiene.linkedWorkItem.patterns</c>: at most <see cref="PrHygieneLimits.MaxPatterns"/> patterns; one that cannot be used is a note and is skipped.</summary>
    private static List<Regex> ReadWorkItemPatterns(Dictionary<object, object> w, List<string> warnings)
    {
        var patterns = new List<Regex>();
        var raw = GetList(w, "patterns") ?? new List<object>();
        for (var i = 0; i < raw.Count; i++)
        {
            if (i >= PrHygieneLimits.MaxPatterns)
            {
                warnings.Add($"prHygiene.linkedWorkItem.patterns: more than {PrHygieneLimits.MaxPatterns} patterns; the patterns from number {PrHygieneLimits.MaxPatterns + 1} onward are ignored");
                break;
            }
            if (ReadHygienePattern(raw[i]?.ToString() ?? "", $"prHygiene.linkedWorkItem.patterns[{i}]", warnings) is { } regex)
                patterns.Add(regex);
        }
        return patterns;
    }

    /// <summary>The <c>prHygiene.linkedIssue</c> rule of the section: off when the key is absent or its mode leaves it off.</summary>
    private static PrLinkedIssueRule ReadLinkedIssue(Dictionary<object, object> section, List<string> warnings)
    {
        if (AsMap(section, "linkedIssue") is not { } li || ReadHygieneMode(li, "prHygiene.linkedIssue", warnings) is not (true, var linkedIssueMode))
            return new PrLinkedIssueRule();
        return new PrLinkedIssueRule
        {
            Enabled = true,
            Mode = linkedIssueMode,
            AllowedRepositories = ReadAllowedRepositories(li, warnings),
            RequiredLabel = ReadRequiredLabel(li, warnings),
            AllowClosedCompleted = GetBool(li, "allowClosedCompleted", false),
            RequireClosingReference = GetBool(li, "requireClosingReference", true),
            Severity = ReadHygieneSeverity(li, "prHygiene.linkedIssue", warnings)
        };
    }

    /// <summary>The <c>prHygiene.docstrings</c> rule of the section: off when the key is absent or its mode leaves it off.</summary>
    private static PrDocstringsRule ReadDocstrings(Dictionary<object, object> section, List<string> warnings) =>
        AsMap(section, "docstrings") is { } map && ReadHygieneMode(map, "prHygiene.docstrings", warnings) is (true, var mode)
            ? ReadDocstringsRule(map, mode, warnings)
            : new PrDocstringsRule();

    /// <summary>
    /// Reads the keys of <c>prHygiene.docstrings</c> after its mode: <c>minCoverage</c> (a whole number from 0 to 100; the default otherwise, with a note),
    /// <c>excludePaths</c> (<see cref="ReadDocstringExcludePaths"/>) and <c>severity</c>.
    /// </summary>
    private static PrDocstringsRule ReadDocstringsRule(Dictionary<object, object> map, PrCheckMode mode, List<string> warnings)
    {
        var minCoverage = PrHygieneLimits.DefaultDocstringMinCoverage;
        if (map.TryGetValue("minCoverage", out var value) && value != null)
        {
            var parsed = GetInt(map, "minCoverage");
            if (parsed is >= 0 and <= 100)
                minCoverage = parsed.Value;
            else
                warnings.Add($"prHygiene.docstrings.minCoverage: '{SanitiseForMessage(value.ToString())}' is not a whole number from 0 to 100; using {PrHygieneLimits.DefaultDocstringMinCoverage}");
        }

        return new PrDocstringsRule
        {
            Enabled = true,
            Mode = mode,
            MinCoverage = minCoverage,
            ExcludePaths = ReadDocstringExcludePaths(map, warnings),
            Severity = ReadHygieneSeverity(map, "prHygiene.docstrings", warnings)
        };
    }

    /// <summary>
    /// <c>prHygiene.docstrings.excludePaths</c>: only a list replaces the built-in test globs, so an empty list excludes nothing, and an absent or empty key
    /// or a value that is not a list (a single string, for example) keeps them, the last with a warning.
    /// </summary>
    private static IReadOnlyList<string> ReadDocstringExcludePaths(Dictionary<object, object> map, List<string> warnings)
    {
        if (!map.TryGetValue("excludePaths", out var raw) || raw == null)
            return PrHygieneLimits.DefaultDocstringExcludePaths;
        if (GetList(map, "excludePaths") is not { } list)
        {
            warnings.Add("prHygiene.docstrings.excludePaths: expected a list of globs; using the default");
            return PrHygieneLimits.DefaultDocstringExcludePaths;
        }
        return PathExclusion.CleanGlobs(list.Select(v => TextNormaliser.StripUnsafeCharacters(v?.ToString())), "prHygiene.docstrings.excludePaths", warnings);
    }

    /// <summary>
    /// Reads <c>prHygiene.overrides</c>: <c>enabled</c> (default false), <c>checks</c> (check ids; an entry is matched by <see cref="PrOverrides.CanonicalCheckId"/>, so letter case and invisible
    /// characters cannot make an unknown name look like a known one, and is stored in its canonical form) and <c>allowedUsers</c> (GitHub logins, at most
    /// <see cref="PrHygieneLimits.MaxOverrideAllowedUsers"/>). An entry that is not a check id or not a login is a note and is skipped, so a mistake never widens what can be overridden.
    /// </summary>
    private static PrOverridesRule ReadOverridesRule(Dictionary<object, object> map, List<string> warnings)
    {
        var checks = ReadOverrideChecks(map, warnings);
        var users = ReadOverrideAllowedUsers(map, warnings);
        return new PrOverridesRule { Enabled = GetBool(map, "enabled", false), Checks = checks, AllowedUsers = users };
    }

    /// <summary><c>prHygiene.overrides.checks</c>: each known check id once, in its canonical form; any other entry is a note and is skipped.</summary>
    private static List<string> ReadOverrideChecks(Dictionary<object, object> map, List<string> warnings)
    {
        var checks = new List<string>();
        var rawChecks = GetList(map, "checks") ?? new List<object>();
        for (var i = 0; i < rawChecks.Count; i++)
        {
            var text = rawChecks[i]?.ToString() ?? "";
            var canonical = PrOverrides.CanonicalCheckId(text);
            if (canonical == null)
                warnings.Add($"prHygiene.overrides.checks[{i}]: '{SanitiseForMessage(text)}' is not a pre-merge check id ({string.Join(", ", PrOverrides.CheckIds)}); ignored");
            else if (!checks.Contains(canonical, StringComparer.Ordinal))
                checks.Add(canonical);
        }
        return checks;
    }

    /// <summary><c>prHygiene.overrides.allowedUsers</c>: the GitHub logins, at most <see cref="PrHygieneLimits.MaxOverrideAllowedUsers"/>; any other entry is a note and is skipped.</summary>
    private static List<string> ReadOverrideAllowedUsers(Dictionary<object, object> map, List<string> warnings)
    {
        var users = new List<string>();
        var rawUsers = GetList(map, "allowedUsers") ?? new List<object>();
        for (var i = 0; i < rawUsers.Count; i++)
        {
            if (users.Count >= PrHygieneLimits.MaxOverrideAllowedUsers)
            {
                warnings.Add($"prHygiene.overrides.allowedUsers: more than {PrHygieneLimits.MaxOverrideAllowedUsers} logins; the later entries are ignored");
                break;
            }
            var login = rawUsers[i]?.ToString() ?? "";
            if (PrOverrides.IsLogin(login))
                users.Add(login);
            else
                warnings.Add($"prHygiene.overrides.allowedUsers[{i}]: '{SanitiseForMessage(login)}' is not a GitHub login; ignored");
        }
        return users;
    }

    /// <summary>
    /// Reads the keys of <c>prHygiene.scope</c> after its mode: <c>heading</c> (1 to 80 characters, one line), <c>sources</c> (<c>description</c> and
    /// <c>linkedIssue</c>), <c>alwaysInScope</c> (path globs; the built-in list when the key is absent, none for an empty list), <c>requireDeclared</c>,
    /// <c>maxFiles</c> (1 to 100) and <c>severity</c>. A value that cannot be used is a note and the default is used, or the entry is skipped; the rule still runs.
    /// </summary>
    private static PrScopeRule ReadScopeRule(Dictionary<object, object> map, PrCheckMode mode, List<string> warnings)
    {
        var heading = ReadScopeHeading(map, warnings);
        var (useDescription, useLinkedIssue) = ReadScopeSources(map, warnings);
        var alwaysInScope = ReadScopeAlwaysInScope(map, warnings);
        var maxFiles = ReadScopeMaxFiles(map, warnings);

        return new PrScopeRule
        {
            Enabled = true,
            Mode = mode,
            Heading = heading,
            UseDescription = useDescription,
            UseLinkedIssue = useLinkedIssue,
            AlwaysInScope = alwaysInScope,
            RequireDeclared = GetBool(map, "requireDeclared", false),
            MaxFiles = maxFiles,
            Severity = ReadHygieneSeverity(map, "prHygiene.scope", warnings)
        };
    }

    /// <summary><c>prHygiene.scope.heading</c>: 1 to <see cref="PrHygieneLimits.MaxScopeHeadingLength"/> characters after unsafe characters are removed, or the default.</summary>
    private static string ReadScopeHeading(Dictionary<object, object> map, List<string> warnings)
    {
        var heading = PrHygieneLimits.DefaultScopeHeading;
        if (map.ContainsKey("heading"))
        {
            var text = TextNormaliser.StripUnsafeCharacters(GetString(map, "heading")).Trim();
            if (text.Length > 0 && text.Length <= PrHygieneLimits.MaxScopeHeadingLength)
                heading = text;
            else
                warnings.Add($"prHygiene.scope.heading: not a heading of 1 to {PrHygieneLimits.MaxScopeHeadingLength} characters; using '{PrHygieneLimits.DefaultScopeHeading}'");
        }
        return heading;
    }

    /// <summary><c>prHygiene.scope.sources</c>: whether to read the description and the linked issue; both when the key is absent or names no usable source.</summary>
    private static (bool UseDescription, bool UseLinkedIssue) ReadScopeSources(Dictionary<object, object> map, List<string> warnings)
    {
        if (!map.ContainsKey("sources"))
            return (true, true);
        bool description = false, linkedIssue = false;
        foreach (var item in GetList(map, "sources") ?? new List<object>())
        {
            var name = TextNormaliser.StripUnsafeCharacters(item?.ToString()).Trim();
            if (string.Equals(name, "description", StringComparison.OrdinalIgnoreCase))
                description = true;
            else if (string.Equals(name, "linkedIssue", StringComparison.OrdinalIgnoreCase))
                linkedIssue = true;
            else
                warnings.Add($"prHygiene.scope.sources: '{SanitiseForMessage(name)}' is not description or linkedIssue; ignored");
        }
        if (description || linkedIssue)
            return (description, linkedIssue);
        warnings.Add("prHygiene.scope.sources: no usable source; using description and linkedIssue");
        return (true, true);
    }

    /// <summary><c>prHygiene.scope.alwaysInScope</c>: the built-in list when the key is absent; otherwise its usable globs, none for an empty list or a value that is not a list.</summary>
    private static IReadOnlyList<string> ReadScopeAlwaysInScope(Dictionary<object, object> map, List<string> warnings)
    {
        if (!map.ContainsKey("alwaysInScope"))
            return PrHygieneLimits.DefaultAlwaysInScope;
        var raw = (GetList(map, "alwaysInScope") ?? new List<object>()).Select(v => TextNormaliser.StripUnsafeCharacters(v?.ToString()));
        return PathExclusion.CleanGlobs(raw, "prHygiene.scope.alwaysInScope", warnings);
    }

    /// <summary><c>prHygiene.scope.maxFiles</c>: a whole number from 1 to <see cref="PrHygieneLimits.MaxScopeMaxFiles"/>, or the default.</summary>
    private static int ReadScopeMaxFiles(Dictionary<object, object> map, List<string> warnings)
    {
        var maxFiles = PrHygieneLimits.DefaultScopeMaxFiles;
        if (map.TryGetValue("maxFiles", out var maxFilesValue) && maxFilesValue != null)
        {
            var parsed = GetInt(map, "maxFiles");
            if (parsed is >= 1 and <= PrHygieneLimits.MaxScopeMaxFiles)
                maxFiles = parsed.Value;
            else
                warnings.Add($"prHygiene.scope.maxFiles: '{SanitiseForMessage(maxFilesValue.ToString())}' is not a whole number from 1 to {PrHygieneLimits.MaxScopeMaxFiles}; using {PrHygieneLimits.DefaultScopeMaxFiles}");
        }
        return maxFiles;
    }

    // A repository name as GitHub writes it: <org>/<repo>, with letters, digits and hyphens in the organisation and also '.' and '_' in the repository.
    private static readonly Regex RepositoryName = new(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>True when <paramref name="value"/> has the form <c>&lt;org&gt;/&lt;repo&gt;</c> that <c>prHygiene.linkedIssue.allowedRepositories</c> accepts.</summary>
    internal static bool IsRepositoryName(string value)
    {
        try
        {
            return RepositoryName.IsMatch(value) && !value.EndsWith("/.", StringComparison.Ordinal) && !value.EndsWith("/..", StringComparison.Ordinal);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> ReadAllowedRepositories(Dictionary<object, object> rule, List<string> warnings)
    {
        var result = new List<string>();
        var raw = GetList(rule, "allowedRepositories") ?? new List<object>();
        for (var i = 0; i < raw.Count; i++)
        {
            if (i >= PrHygieneLimits.MaxAllowedRepositories)
            {
                warnings.Add($"prHygiene.linkedIssue.allowedRepositories: more than {PrHygieneLimits.MaxAllowedRepositories} repositories; the entries from number {PrHygieneLimits.MaxAllowedRepositories + 1} onward are ignored");
                break;
            }
            var value = raw[i]?.ToString()?.Trim() ?? "";
            if (IsRepositoryName(value))
                result.Add(value);
            else
                warnings.Add($"prHygiene.linkedIssue.allowedRepositories[{i}]: '{SanitiseForMessage(value)}' is not of the form <org>/<repo>; ignored");
        }
        return result;
    }

    /// <summary>The required label, or null for none: a missing key, an empty value, or YAML null (<c>null</c> or <c>~</c>). A label longer than <see cref="PrHygieneLimits.MaxRequiredLabelLength"/> characters is reported and ignored.</summary>
    private static string? ReadRequiredLabel(Dictionary<object, object> rule, List<string> warnings)
    {
        var text = TextNormaliser.StripUnsafeCharacters(GetString(rule, "requiredLabel")).Trim();
        if (text.Length == 0 || text == "~" || string.Equals(text, "null", StringComparison.OrdinalIgnoreCase))
            return null;
        if (text.Length <= PrHygieneLimits.MaxRequiredLabelLength)
            return text;
        warnings.Add($"prHygiene.linkedIssue.requiredLabel: longer than {PrHygieneLimits.MaxRequiredLabelLength} characters; ignored, so no label is checked");
        return null;
    }

    /// <summary>A nested map of a section, whichever dictionary type the YAML reader produced; null when the key is absent or not a map.</summary>
    private static Dictionary<object, object>? AsMap(Dictionary<object, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var node))
            return null;
        return node switch
        {
            Dictionary<object, object> map => map,
            Dictionary<string, object> stringMap => stringMap.ToDictionary(kv => (object)kv.Key, kv => kv.Value),
            _ => null
        };
    }

    /// <summary>The values of <c>prHygiene.&lt;rule&gt;.mode</c>, lower case. The loader ignores case.</summary>
    public static IReadOnlyList<string> HygieneModeNames { get; } = ["off", "warning", "error"];

    /// <summary>
    /// Whether a <c>prHygiene</c> rule runs, and how its findings gate. <c>mode</c> decides when it is set: <c>off</c> turns the rule off, <c>warning</c> and
    /// <c>error</c> turn it on. Without <c>mode</c> the older key applies: <c>enabled: true</c> runs the rule with findings that gate by their severity
    /// (<see cref="PrCheckMode.BySeverity"/>), and <c>enabled: false</c> or no <c>enabled</c> is off. A <c>mode</c> that is not one of
    /// <see cref="HygieneModeNames"/> is reported and ignored, so <c>enabled</c> applies. When <c>mode</c> and <c>enabled</c> disagree (for example
    /// <c>mode: error</c> with <c>enabled: false</c>), <c>mode</c> wins and the conflict is reported.
    /// </summary>
    internal static (bool Enabled, PrCheckMode Mode) ReadHygieneMode(Dictionary<object, object> rule, string loc, List<string> warnings)
    {
        var enabledText = GetString(rule, "enabled");
        var enabled = ParseBool(enabledText, false, out _);
        if (GetString(rule, "mode") is not { } modeText)
            return (enabled, PrCheckMode.BySeverity);

        var modeName = modeText.Trim().ToLowerInvariant();
        (bool Enabled, PrCheckMode Mode)? chosen = modeName switch
        {
            "off" => (false, PrCheckMode.BySeverity),
            "warning" => (true, PrCheckMode.Warning),
            "error" => (true, PrCheckMode.Error),
            _ => null
        };
        if (chosen == null)
        {
            var fallback = enabled ? "the rule runs because enabled is true, and its findings gate by their severity" : "the rule is off because enabled is not true";
            warnings.Add($"{loc}.mode: '{SanitiseForMessage(modeText)}' is not off, warning or error; ignored, so {fallback}");
            return (enabled, PrCheckMode.BySeverity);
        }
        if (enabledText != null && enabled != chosen.Value.Enabled)
        {
            var state = chosen.Value.Enabled ? "on" : "off";
            var enabledName = enabled ? "true" : "false";
            warnings.Add($"{loc}: mode '{modeName}' and enabled: {enabledName} disagree; mode wins, so the rule is {state}. Set only {loc}.mode in the policy you own: enabled is read only when no layer sets mode");
        }
        return chosen.Value;
    }

    /// <summary>Reads <c>prHygiene.description.template</c>: <c>enabled</c>, <c>minSectionLength</c> (0 to 2000) and up to 20 <c>placeholders</c> of 200 characters. A value that cannot be used is a note and is ignored.</summary>
    private static PrDescriptionTemplateRule ReadDescriptionTemplate(Dictionary<object, object> description, List<string> warnings)
    {
        if (AsMap(description, "template") is not { } template)
            return new PrDescriptionTemplateRule();
        var placeholders = new List<string>();
        var raw = GetList(template, "placeholders") ?? new List<object>();
        for (var i = 0; i < raw.Count; i++)
        {
            if (i >= PrHygieneLimits.MaxPlaceholders)
            {
                warnings.Add($"prHygiene.description.template.placeholders: more than {PrHygieneLimits.MaxPlaceholders} texts; the texts from number {PrHygieneLimits.MaxPlaceholders + 1} onward are ignored");
                break;
            }
            var text = TextNormaliser.StripUnsafeCharacters(raw[i]?.ToString()).Trim();
            if (text.Length == 0)
                warnings.Add($"prHygiene.description.template.placeholders[{i}]: empty; ignored");
            else if (text.Length > PrHygieneLimits.MaxPlaceholderLength)
                warnings.Add($"prHygiene.description.template.placeholders[{i}]: longer than {PrHygieneLimits.MaxPlaceholderLength} characters; ignored");
            else
                placeholders.Add(text);
        }
        return new PrDescriptionTemplateRule
        {
            Enabled = GetBool(template, "enabled", false),
            MinSectionLength = ReadMinLength(template, "prHygiene.description.template", PrHygieneLimits.DefaultMinSectionLength, warnings, "minSectionLength"),
            Placeholders = placeholders
        };
    }

    private static int ReadMinLength(Dictionary<object, object> rule, string loc, int defaultValue, List<string> warnings, string key = "minLength")
    {
        if (!rule.TryGetValue(key, out var value) || value == null)
            return defaultValue;
        var parsed = GetInt(rule, key);
        if (parsed is >= 0 and <= PrHygieneLimits.MaxMinLength)
            return parsed.Value;
        warnings.Add($"{loc}.{key}: '{SanitiseForMessage(value.ToString())}' is not a whole number from 0 to {PrHygieneLimits.MaxMinLength}; using {defaultValue}");
        return defaultValue;
    }

    private static Severity ReadHygieneSeverity(Dictionary<object, object> rule, string loc, List<string> warnings)
    {
        if (GetString(rule, "severity") is not { } text)
            return Severity.Minor;
        var name = Enum.GetNames<Severity>().FirstOrDefault(n => string.Equals(n, text.Trim(), StringComparison.OrdinalIgnoreCase));
        if (name != null)
            return Enum.Parse<Severity>(name);
        warnings.Add($"{loc}.severity: '{SanitiseForMessage(text)}' is not Info, Minor, Major or Blocker; using Minor");
        return Severity.Minor;
    }

    private static Regex? ReadHygienePattern(string pattern, string loc, List<string> warnings)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            warnings.Add($"{loc}: empty; ignored");
            return null;
        }
        if (pattern.Length > CustomRuleLimits.MaxPatternLength)
        {
            warnings.Add($"{loc}: longer than {CustomRuleLimits.MaxPatternLength} characters; ignored");
            return null;
        }
        try
        {
            return CompileCustomPattern(pattern);
        }
        catch (ArgumentException ex)
        {
            var reason = ex is RegexParseException parse ? $" ({parse.Error})" : "";
            warnings.Add($"{loc}: not a valid regular expression{reason}; ignored");
            return null;
        }
    }

    /// <summary>Reads the <c>templates</c> section: the pull request template, the issue forms and the areas (see <see cref="TemplatesPolicyLoader"/>).</summary>
    public static TemplatesConfig LoadTemplates(string policyPath) => TemplatesPolicyLoader.Load(policyPath);

    /// <summary>Load incident feedback configuration.</summary>
    public static IncidentFeedbackConfig LoadIncidentFeedback(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new IncidentFeedbackConfig();
        var root = DeserializeRoot(policyPath);
        var section = GetSection(root, "incidentFeedback");
        if (section == null)
            return new IncidentFeedbackConfig();
        var enabled = GetBool(section, "enabled", false);
        var incidentDataPath = GetString(section, "incidentDataPath");
        return new IncidentFeedbackConfig { Enabled = enabled, IncidentDataPath = incidentDataPath };
    }

    private static readonly System.Text.RegularExpressions.Regex CustomRuleIdPattern = new(
        "^[A-Za-z][A-Za-z0-9._-]{0,63}$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Load and validate the customRules section: <c>enabled</c> and a <c>rules</c> list of
    /// <c>id</c>, <c>pattern</c>, <c>include</c>, <c>exclude</c>, <c>severity</c>, <c>message</c>, <c>suggestion</c>, <c>replacement</c> and <c>addedLinesOnly</c>.
    /// A rule with a missing, malformed or duplicate id, a missing, over-long or invalid pattern, or an unusable glob is skipped and
    /// reported in <see cref="CustomRulesConfig.Warnings"/>; the other rules still run. An unknown severity becomes Minor and a
    /// non-boolean <c>addedLinesOnly</c> becomes true, each with a warning. A <c>replacement</c> that fails <see cref="TryReadReplacement"/> is dropped with a warning and the rule still runs without a fix. Rules past <see cref="CustomRuleLimits.MaxRules"/> are ignored.
    /// A missing section, or <c>enabled: false</c>, returns a disabled config with no warnings.
    /// </summary>
    public static CustomRulesConfig LoadCustomRules(string policyPath)
    {
        if (!File.Exists(policyPath))
            return new CustomRulesConfig();
        var section = GetSection(DeserializeRoot(policyPath), "customRules");
        if (section == null || !GetBool(section, "enabled", true))
            return new CustomRulesConfig();

        var warnings = new List<string>();
        var rules = new List<CustomRule>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = GetList(section, "rules") ?? new List<object>();
        for (var i = 0; i < list.Count; i++)
        {
            if (i >= CustomRuleLimits.MaxRules)
            {
                warnings.Add($"customRules.rules: more than {CustomRuleLimits.MaxRules} rules; the rules from number {CustomRuleLimits.MaxRules + 1} onward are ignored");
                break;
            }
            var loc = $"customRules.rules[{i}]";
            if (list[i] is not Dictionary<object, object> d)
            {
                warnings.Add($"{loc}: expected a map; rule skipped");
                continue;
            }
            if (ReadCustomRule(d, loc, ids, warnings) is { } rule)
                rules.Add(rule);
        }
        return new CustomRulesConfig { Enabled = true, Rules = rules, Warnings = warnings };
    }

    /// <summary>One rule of <c>customRules.rules</c>, or null when it is skipped; each problem is added to <paramref name="warnings"/> (<see cref="LoadCustomRules"/>).</summary>
    private static CustomRule? ReadCustomRule(Dictionary<object, object> d, string loc, HashSet<string> ids, List<string> warnings)
    {
        var id = ReadCustomRuleId(d, loc, ids, warnings);
        if (id == null)
            return null;
        loc = $"{loc} (id '{id}')";

        var regex = ReadCustomRulePattern(d, loc, warnings);
        if (regex == null)
            return null;

        if (!TryCompileGlobs(d, "include", loc, warnings, out var include)
            || !TryCompileGlobs(d, "exclude", loc, warnings, out var exclude))
            return null;

        var severity = ReadCustomRuleSeverity(d, loc, warnings);
        var addedLinesOnly = ReadCustomRuleAddedLinesOnly(d, loc, warnings);
        var replacement = ReadCustomRuleReplacement(d, regex, loc, warnings);

        return new CustomRule
        {
            Id = id,
            Pattern = regex,
            Include = include,
            Exclude = exclude,
            Severity = severity,
            Message = CleanText(GetString(d, "message")),
            Suggestion = CleanText(GetString(d, "suggestion")),
            Replacement = replacement,
            AddedLinesOnly = addedLinesOnly
        };
    }

    /// <summary>The trimmed id of a custom rule, or null when it is missing, malformed or used by an earlier rule; a new id is added to <paramref name="ids"/>.</summary>
    private static string? ReadCustomRuleId(Dictionary<object, object> d, string loc, HashSet<string> ids, List<string> warnings)
    {
        var id = GetString(d, "id")?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            warnings.Add($"{loc}: id is missing; rule skipped");
            return null;
        }
        if (!CustomRuleIdPattern.IsMatch(id))
        {
            warnings.Add($"{loc}: id '{SanitiseForMessage(id)}' is not valid (start with a letter, then letters, digits, '.', '_' or '-', at most 64 characters); rule skipped");
            return null;
        }
        if (!ids.Add(id))
        {
            warnings.Add($"{loc}: id '{id}' is used by an earlier rule; rule skipped");
            return null;
        }
        return id;
    }

    /// <summary>The compiled pattern of a custom rule, or null when it is missing, too long or not a valid regular expression.</summary>
    private static System.Text.RegularExpressions.Regex? ReadCustomRulePattern(Dictionary<object, object> d, string loc, List<string> warnings)
    {
        var pattern = GetString(d, "pattern");
        if (string.IsNullOrEmpty(pattern))
        {
            warnings.Add($"{loc}: pattern is missing; rule skipped");
            return null;
        }
        if (pattern.Length > CustomRuleLimits.MaxPatternLength)
        {
            warnings.Add($"{loc}: pattern is longer than {CustomRuleLimits.MaxPatternLength} characters; rule skipped");
            return null;
        }
        try
        {
            return CompileCustomPattern(pattern);
        }
        catch (ArgumentException ex)
        {
            var reason = ex is System.Text.RegularExpressions.RegexParseException parse ? $" ({parse.Error})" : "";
            warnings.Add($"{loc}: pattern is not a valid regular expression{reason}; rule skipped");
            return null;
        }
    }

    /// <summary>The severity of a custom rule; an unknown name is Minor, with a warning.</summary>
    private static Severity ReadCustomRuleSeverity(Dictionary<object, object> d, string loc, List<string> warnings)
    {
        var severity = Severity.Minor;
        if (GetString(d, "severity") is { } sevText)
        {
            var name = Enum.GetNames<Severity>().FirstOrDefault(n => string.Equals(n, sevText.Trim(), StringComparison.OrdinalIgnoreCase));
            if (name != null)
                severity = Enum.Parse<Severity>(name);
            else
                warnings.Add($"{loc}: severity '{SanitiseForMessage(sevText)}' is not Info, Minor, Major or Blocker; using Minor");
        }
        return severity;
    }

    /// <summary>The <c>addedLinesOnly</c> of a custom rule; a value that is not a boolean is true, with a warning.</summary>
    private static bool ReadCustomRuleAddedLinesOnly(Dictionary<object, object> d, string loc, List<string> warnings)
    {
        var addedLinesOnly = true;
        if (GetString(d, "addedLinesOnly") is { } aloText)
        {
            addedLinesOnly = ParseBool(aloText, true, out var recognised);
            if (!recognised)
                warnings.Add($"{loc}: addedLinesOnly '{SanitiseForMessage(aloText)}' is not a boolean; using true");
        }
        return addedLinesOnly;
    }

    /// <summary>The <c>replacement</c> of a custom rule, or null when there is none or it fails <see cref="TryReadReplacement"/>, with a warning.</summary>
    private static string? ReadCustomRuleReplacement(Dictionary<object, object> d, System.Text.RegularExpressions.Regex regex, string loc, List<string> warnings)
    {
        string? replacement = null;
        if (GetString(d, "replacement") is { } replacementText)
        {
            if (TryReadReplacement(replacementText, regex, out var cleanedReplacement, out var replacementProblem))
                replacement = cleanedReplacement;
            else
                warnings.Add($"{loc}: replacement is not usable ({replacementProblem}); the rule runs without a fix");
        }
        return replacement;
    }

    /// <summary>
    /// Checks the <c>replacement</c> of a custom rule against its compiled <paramref name="pattern"/>. Line breaks are normalised to <c>\n</c> and one
    /// trailing line break is dropped (a YAML block scalar ends with one). The replacement is refused when it is longer than
    /// <see cref="CustomRuleLimits.MaxReplacementLength"/> characters or has more than <see cref="CustomRuleLimits.MaxFixLines"/> lines, holds a control
    /// character other than a line break or a tab, or a format character (bidirectional controls and zero-width characters can disguise code), or uses a
    /// substitution that this feature does not support or that names a group the pattern does not have. Supported substitutions are <c>$n</c>, <c>${name}</c>,
    /// <c>$&amp;</c> and <c>$$</c>; <c>$`</c>, <c>$'</c>, <c>$+</c> and <c>$_</c> paste text from outside the match and are refused. An empty replacement is valid and removes the line.
    /// </summary>
    internal static bool TryReadReplacement(string value, System.Text.RegularExpressions.Regex pattern, out string replacement, out string problem)
    {
        replacement = "";
        var text = value.Replace("\r\n", "\n");
        if (text.EndsWith('\n'))
            text = text[..^1];
        if (!TryCheckReplacementText(text, out problem) || !TryCheckSubstitutions(text, pattern, out problem))
            return false;

        replacement = text;
        return true;
    }

    /// <summary>The length, line and character checks of <see cref="TryReadReplacement"/>.</summary>
    private static bool TryCheckReplacementText(string text, out string problem)
    {
        problem = "";
        if (text.Length > CustomRuleLimits.MaxReplacementLength)
        {
            problem = $"longer than {CustomRuleLimits.MaxReplacementLength} characters";
            return false;
        }
        if (text.Count(c => c == '\n') + 1 > CustomRuleLimits.MaxFixLines)
        {
            problem = $"more than {CustomRuleLimits.MaxFixLines} lines";
            return false;
        }
        foreach (var c in text)
        {
            if (c is '\n' or '\t')
                continue;
            if (TextNormaliser.IsUnsafeForMessage(c))
            {
                problem = "it holds a control, invisible or direction-changing character";
                return false;
            }
        }
        return true;
    }

    /// <summary>The substitution checks of <see cref="TryReadReplacement"/>: each <c>$</c> that is not the last character starts one.</summary>
    private static bool TryCheckSubstitutions(string text, System.Text.RegularExpressions.Regex pattern, out string problem)
    {
        problem = "";
        var groups = pattern.GetGroupNumbers();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '$' || i + 1 >= text.Length)
                continue;
            if (!TryReadSubstitution(text, i, pattern, groups, out var last, out problem))
                return false;
            i = last;
        }
        return true;
    }

    /// <summary>
    /// Checks the substitution whose <c>$</c> is at <paramref name="dollar"/>. <paramref name="last"/> is the index of its last character, or
    /// <paramref name="dollar"/> itself when the next character is plain text.
    /// </summary>
    private static bool TryReadSubstitution(string text, int dollar, System.Text.RegularExpressions.Regex pattern, int[] groups, out int last, out string problem)
    {
        problem = "";
        last = dollar;
        var next = text[dollar + 1];
        if (next is '$' or '&')
        {
            last = dollar + 1;
            return true;
        }
        if (next is '`' or '\'' or '+' or '_')
        {
            problem = $"the substitution '${next}' is not supported";
            return false;
        }
        if (next is >= '0' and <= '9')
            return TryReadNumberedGroup(text, dollar, groups, out last, out problem);
        if (next == '{')
            return TryReadNamedGroup(text, dollar, pattern, groups, out last, out problem);
        return true;
    }

    /// <summary>A <c>$n</c> substitution: at most three digits that name a group of the pattern.</summary>
    private static bool TryReadNumberedGroup(string text, int dollar, int[] groups, out int last, out string problem)
    {
        problem = "";
        var end = dollar + 1;
        while (end < text.Length && text[end] is >= '0' and <= '9')
            end++;
        last = end - 1;
        if (end - (dollar + 1) > 3 || !groups.Contains(int.Parse(text[(dollar + 1)..end], System.Globalization.CultureInfo.InvariantCulture)))
        {
            problem = $"'{text[dollar..end]}' names a group that the pattern does not have";
            return false;
        }
        return true;
    }

    /// <summary>A <c>${name}</c> substitution: a group number of at most three digits, or a group name of at most 64 characters, that the pattern has.</summary>
    private static bool TryReadNamedGroup(string text, int dollar, System.Text.RegularExpressions.Regex pattern, int[] groups, out int last, out string problem)
    {
        problem = "";
        var close = text.IndexOf('}', dollar + 2);
        last = close;
        var name = close < 0 ? "" : text[(dollar + 2)..close];
        var known = name.Length > 0 && name.Length <= 64
            && (name.All(char.IsAsciiDigit)
                ? name.Length <= 3 && groups.Contains(int.Parse(name, System.Globalization.CultureInfo.InvariantCulture))
                : pattern.GroupNumberFromName(name) >= 0);
        if (!known)
        {
            problem = "a '${...}' substitution does not name a group of the pattern";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Reads <c>review.suggestions.enabled</c>: whether the workflow may post the fixes of the findings as suggestions on the pull request.
    /// Off unless the value is a recognised true spelling; a missing file, section or key, or an unrecognised value, is off.
    /// </summary>
    public static ReviewSuggestionsConfig LoadReviewSuggestions(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReviewSuggestionsConfig();
        var review = GetSection(DeserializeRoot(policyPath), "review");
        if (review == null || !review.TryGetValue("suggestions", out var node))
            return new ReviewSuggestionsConfig();
        Dictionary<object, object>? suggestions = null;
        if (node is Dictionary<object, object> map)
            suggestions = map;
        else if (node is Dictionary<string, object> stringMap)
            suggestions = stringMap.ToDictionary(kv => (object)kv.Key, kv => kv.Value);
        return suggestions == null
            ? new ReviewSuggestionsConfig()
            : new ReviewSuggestionsConfig { Enabled = GetBool(suggestions, "enabled", false) };
    }

    /// <summary>
    /// Reads <c>report.annotations.minSeverity</c>: the lowest severity that <c>results.sarif</c> carries to Code Scanning. The value is Info, Minor, Major or Blocker in any case.
    /// A missing file, section or key gives Minor. A value that is not one of the four names (a number, another word, a list) gives Minor and one warning, so a typo never hides findings
    /// from the annotations without a note. Like every severity of the policy it is matched by name, never by number.
    /// </summary>
    public static ReportAnnotationsConfig LoadReportAnnotations(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportAnnotationsConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || !report.TryGetValue("annotations", out var node))
            return new ReportAnnotationsConfig();
        Dictionary<object, object>? annotations = null;
        if (node is Dictionary<object, object> map)
            annotations = map;
        else if (node is Dictionary<string, object> stringMap)
            annotations = stringMap.ToDictionary(kv => (object)kv.Key, kv => kv.Value);
        if (annotations == null || !annotations.TryGetValue("minSeverity", out var value) || value == null)
            return new ReportAnnotationsConfig();

        // A map or list is a wrong-type problem that PolicyValidator reports once.
        if (value is not string && value is System.Collections.IEnumerable)
            return new ReportAnnotationsConfig();
        var text = value.ToString() ?? "";
        var name = Enum.GetNames<Severity>().FirstOrDefault(n => string.Equals(n, text.Trim(), StringComparison.OrdinalIgnoreCase));
        if (name != null)
            return new ReportAnnotationsConfig { MinSeverity = Enum.Parse<Severity>(name) };
        return new ReportAnnotationsConfig
        {
            Warnings = new[] { $"report.annotations.minSeverity: '{SanitiseForMessage(text)}' is not Info, Minor, Major or Blocker; using Minor" }
        };
    }

    /// <summary>
    /// Reads <c>report.sequenceDiagram.enabled</c>: whether <c>report.md</c> carries the call view of the changed code. On when the file, section or key is
    /// missing; off only for a recognised false spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportSequenceDiagramConfig LoadReportSequenceDiagram(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportSequenceDiagramConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || !report.TryGetValue("sequenceDiagram", out var node))
            return new ReportSequenceDiagramConfig();
        Dictionary<object, object>? diagram = null;
        if (node is Dictionary<object, object> map)
            diagram = map;
        else if (node is Dictionary<string, object> stringMap)
            diagram = stringMap.ToDictionary(kv => (object)kv.Key, kv => kv.Value);
        return diagram == null
            ? new ReportSequenceDiagramConfig()
            : new ReportSequenceDiagramConfig { Enabled = GetBool(diagram, "enabled", true) };
    }

    /// <summary>
    /// Reads <c>report.reviewEffort.enabled</c>: whether the run writes the review effort estimate. On unless the value is a recognised false spelling;
    /// a missing file, section or key is on, and an unrecognised value is on with a warning from <see cref="GetBooleanWarnings"/>.
    /// </summary>
    public static ReportReviewEffortConfig LoadReportReviewEffort(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportReviewEffortConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "reviewEffort") is not { } reviewEffort)
            return new ReportReviewEffortConfig();
        return new ReportReviewEffortConfig { Enabled = GetBool(reviewEffort, "enabled", true) };
    }

    /// <summary>
    /// Reads <c>dashboard.details</c>: whether <c>dashboard-record.json</c> carries one entry per finding. On unless the value is a recognised false spelling;
    /// a missing file, section or key is on, and an unrecognised value is on with a warning from <see cref="GetBooleanWarnings"/>.
    /// </summary>
    public static DashboardConfig LoadDashboard(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new DashboardConfig();
        var dashboard = GetSection(DeserializeRoot(policyPath), "dashboard");
        return dashboard == null ? new DashboardConfig() : new DashboardConfig { Details = GetBool(dashboard, "details", true) };
    }

    /// <summary>
    /// Reads <c>report.walkthrough.enabled</c>: whether <c>report.md</c> carries the walkthrough table. On when the file, section or key is missing; off only for a
    /// recognised false spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportWalkthroughConfig LoadReportWalkthrough(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportWalkthroughConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "walkthrough") is not { } walkthrough)
            return new ReportWalkthroughConfig();
        return new ReportWalkthroughConfig { Enabled = GetBool(walkthrough, "enabled", true) };
    }

    /// <summary>
    /// Reads <c>report.preMergeChecks.enabled</c>: whether <c>report.md</c> carries the "Pre-merge checks" block. On when the file, section or key is missing;
    /// off only for a recognised false spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportPreMergeChecksConfig LoadReportPreMergeChecks(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportPreMergeChecksConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "preMergeChecks") is not { } checks)
            return new ReportPreMergeChecksConfig();
        return new ReportPreMergeChecksConfig { Enabled = GetBool(checks, "enabled", true) };
    }

    /// <summary>
    /// Reads <c>report.checkRuns.enabled</c>: whether the repository asks for one GitHub check run per pre-merge check. Off when the file, section or key is
    /// missing; on only for a recognised true spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportCheckRunsConfig LoadReportCheckRuns(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportCheckRunsConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "checkRuns") is not { } checkRuns)
            return new ReportCheckRunsConfig();
        return new ReportCheckRunsConfig { Enabled = GetBool(checkRuns, "enabled", false) };
    }

    /// <summary>
    /// Reads <c>report.securitySurface.enabled</c>: whether the run rates the security surface of the change. On when the file, section or key is missing; off
    /// only for a recognised false spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportSecuritySurfaceConfig LoadReportSecuritySurface(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportSecuritySurfaceConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "securitySurface") is not { } surface)
            return new ReportSecuritySurfaceConfig();
        return new ReportSecuritySurfaceConfig { Enabled = GetBool(surface, "enabled", true) };
    }

    /// <summary>
    /// Reads <c>report.changeType.enabled</c>: whether <c>report.md</c> carries the change type line. On when the file, section or key is missing; off only
    /// for a recognised false spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportChangeTypeConfig LoadReportChangeType(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportChangeTypeConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "changeType") is not { } changeType)
            return new ReportChangeTypeConfig();
        return new ReportChangeTypeConfig { Enabled = GetBool(changeType, "enabled", true) };
    }

    /// <summary>
    /// Reads <c>report.mergeRisk.enabled</c>: whether the run works out the merge risk. On when the file, section or key is missing; off only for a
    /// recognised false spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportMergeRiskConfig LoadReportMergeRisk(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportMergeRiskConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "mergeRisk") is not { } mergeRisk)
            return new ReportMergeRiskConfig();
        return new ReportMergeRiskConfig { Enabled = GetBool(mergeRisk, "enabled", true) };
    }

    /// <summary>
    /// Reads <c>report.reviewDetails.enabled</c>: whether <c>report.md</c> ends with the "Review details" block. On when the file, section or key is missing;
    /// off only for a recognised false spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportReviewDetailsConfig LoadReportReviewDetails(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportReviewDetailsConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "reviewDetails") is not { } details)
            return new ReportReviewDetailsConfig();
        return new ReportReviewDetailsConfig { Enabled = GetBool(details, "enabled", true) };
    }

    /// <summary>
    /// Reads <c>report.sinceLastReview.enabled</c>: whether <c>report.md</c> carries the "Since last review" block. On when the file, section or key is missing;
    /// off only for a recognised false spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportSinceLastReviewConfig LoadReportSinceLastReview(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportSinceLastReviewConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "sinceLastReview") is not { } since)
            return new ReportSinceLastReviewConfig();
        return new ReportSinceLastReviewConfig { Enabled = GetBool(since, "enabled", true) };
    }

    /// <summary>
    /// Reads <c>report.agentPrompt.enabled</c>: whether <c>report.md</c> carries the "Prompt for AI agents" block. On when the file, section or key is missing;
    /// off only for a recognised false spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportAgentPromptConfig LoadReportAgentPrompt(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportAgentPromptConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "agentPrompt") is not { } prompt)
            return new ReportAgentPromptConfig();
        return new ReportAgentPromptConfig { Enabled = GetBool(prompt, "enabled", true) };
    }

    /// <summary>
    /// Reads <c>report.relatedPullRequests.enabled</c>: whether <c>report.md</c> lists related merged pull requests. On when the file, section or key is
    /// missing; off only for a recognised false spelling, so an unrecognised value (which the boolean warnings report) keeps the default.
    /// </summary>
    public static ReportRelatedPullRequestsConfig LoadReportRelatedPullRequests(string policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new ReportRelatedPullRequestsConfig();
        var report = GetSection(DeserializeRoot(policyPath), "report");
        if (report == null || AsMap(report, "relatedPullRequests") is not { } related)
            return new ReportRelatedPullRequestsConfig();
        return new ReportRelatedPullRequestsConfig { Enabled = GetBool(related, "enabled", true) };
    }

    /// <summary>
    /// Compiles a rule pattern culture-invariant with the match timeout. The linear-time non-backtracking engine is used when the
    /// pattern supports it; patterns with lookarounds, backreferences, atomic groups or similar fall back to the backtracking engine.
    /// A pattern that is not valid throws <see cref="ArgumentException"/>.
    /// </summary>
    internal static System.Text.RegularExpressions.Regex CompileCustomPattern(string pattern)
    {
        const System.Text.RegularExpressions.RegexOptions invariant = System.Text.RegularExpressions.RegexOptions.CultureInvariant;
        try
        {
            return new System.Text.RegularExpressions.Regex(
                pattern, invariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking, CustomRuleLimits.MatchTimeout);
        }
        catch (NotSupportedException)
        {
            return new System.Text.RegularExpressions.Regex(pattern, invariant, CustomRuleLimits.MatchTimeout);
        }
    }

    private static string? CleanText(string? value)
    {
        var text = TextNormaliser.StripUnsafeCharacters(value).Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        return text.Length > CustomRuleLimits.MaxTextLength ? text[..CustomRuleLimits.MaxTextLength] : text;
    }

    /// <summary>
    /// Compiles an include or exclude list. A list that is too long or holds an over-long glob makes the whole rule unusable
    /// (returns false), because dropping an include glob would widen the rule to every file.
    /// </summary>
    private static bool TryCompileGlobs(Dictionary<object, object> rule, string key, string loc, List<string> warnings, out IReadOnlyList<System.Text.RegularExpressions.Regex> globs)
    {
        var compiled = new List<System.Text.RegularExpressions.Regex>();
        globs = compiled;
        var values = GetStringList(rule, key);
        if (values.Count > CustomRuleLimits.MaxGlobsPerList)
        {
            warnings.Add($"{loc}: {key} has more than {CustomRuleLimits.MaxGlobsPerList} globs; rule skipped");
            return false;
        }
        foreach (var glob in values)
        {
            if (glob.Length > CustomRuleLimits.MaxGlobLength)
            {
                warnings.Add($"{loc}: a glob in {key} is longer than {CustomRuleLimits.MaxGlobLength} characters; rule skipped");
                return false;
            }
            compiled.Add(CustomRuleGlob.ToRegex(glob.Trim()));
        }
        return true;
    }

    /// <summary>
    /// Reads the policy file as a map. Every loader and the validator read through here, so a file whose anchors and aliases expand past
    /// <see cref="PolicyYamlBudget"/> is never deserialized: it throws <see cref="PolicyYamlTooComplexException"/>.
    /// </summary>
    internal static Dictionary<string, object> DeserializeRoot(string policyPath)
    {
        var yaml = File.ReadAllText(policyPath);
        PolicyYamlBudget.ThrowIfTooComplex(yaml);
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
            AddObjectKeyedEntries(result, nested);
        else if (v is Dictionary<string, object> stringNested)
            AddStringKeyedEntries(result, stringNested);
        return result;
    }

    /// <summary>The entries of a map read from YAML, with trimmed keys; an entry with no key or an empty one is skipped, and a later key wins.</summary>
    private static void AddObjectKeyedEntries(Dictionary<string, string> result, Dictionary<object, object> nested)
    {
        foreach (var kv in nested)
        {
            var k = kv.Key?.ToString()?.Trim();
            var val = kv.Value?.ToString() ?? "";
            if (!string.IsNullOrEmpty(k))
                result[k] = val;
        }
    }

    /// <summary>The entries of a string-keyed map (a merged policy), with trimmed keys; an empty key is skipped, and a later key wins.</summary>
    private static void AddStringKeyedEntries(Dictionary<string, string> result, Dictionary<string, object> nested)
    {
        foreach (var kv in nested)
        {
            var k = kv.Key?.Trim();
            if (!string.IsNullOrEmpty(k))
                result[k] = kv.Value?.ToString() ?? "";
        }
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
