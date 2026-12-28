using System.Text.Json;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// Characterisation tests: what <see cref="PolicyLoader.GetEffectivePolicyPath"/>, <see cref="PolicyLoader.LoadPrRisk"/>,
/// <see cref="PolicyLoader.GetAIConfigWarnings"/>, <see cref="PolicyLoader.LoadCustomRules"/> and <see cref="PolicyLoader.TryReadReplacement"/> give for
/// deliberately bad and edge-case inputs: the warning texts and their order, the chosen path, the loaded values and the replacements. They pin the
/// behaviour so that a change to how these functions are organised cannot change it.
/// </summary>
public class PolicyLoaderSplitSnapshotTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-split-snapshot-{Guid.NewGuid():N}");

    public PolicyLoaderSplitSnapshotTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Policy(string yaml, string name = "policy.yml")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, yaml);
        return path;
    }

    // --- GetEffectivePolicyPath: the chosen path and the progress lines ---

    private const string BaseYaml = "schemaVersion: \"0.9\"\ngate:\n  failThreshold: Major\nsecretScan:\n  enabled: true\nbaseOnly: 1\n";

    // gate and prRisk override the base; secretScan has no value, so the base keeps it; repoExtra is outside the table and is kept for PolicyValidator.
    private const string RepoYaml = "schemaVersion: \"1.0\"\ngate:\n  failThreshold: Minor\nsecretScan:\nprRisk:\n  enabled: false\nrepoExtra: { a: 1 }\n";

    // The chosen path and the progress lines, one per line.
    private (string Path, string Log) Effective(string? basePath, string? repoPath, bool overlay)
    {
        var log = new List<string>();
        var path = PolicyLoader.GetEffectivePolicyPath(basePath, repoPath, overlay, log.Add);
        return (path, string.Join("\n", log));
    }

    [Fact]
    public void EffectivePath_WithTheOverlayOff_IsTheRepoPolicy_ElseTheBase_ElseTheRepoPathAsGiven()
    {
        var basePath = Policy(BaseYaml, "base.yml");
        var repoPath = Policy(RepoYaml, "repo.yml");
        var missing = Path.Combine(_dir, "missing.yml");
        const string off = "Policy overlay: disabled (EIP_POLICY_OVERLAY=false).";

        Assert.Equal((repoPath, off), Effective(basePath, repoPath, false));
        Assert.Equal((repoPath, off), Effective(null, repoPath, false));
        Assert.Equal((basePath, off), Effective(basePath, null, false));
        Assert.Equal((missing, off), Effective(missing, missing, false));
    }

    [Fact]
    public void EffectivePath_WithOnePolicyOrNone_IsThatPolicy_AndSaysWhich()
    {
        var basePath = Policy(BaseYaml, "base.yml");
        var repoPath = Policy(RepoYaml, "repo.yml");
        var missing = Path.Combine(_dir, "missing.yml");

        Assert.Equal((repoPath, $"Policy overlay: repo policy only (no base found). Using {repoPath}"), Effective(null, repoPath, true));
        Assert.Equal((basePath, $"Policy overlay: base policy only (no repo override found). Using {basePath}"), Effective(basePath, missing, true));
        Assert.Equal((missing, ""), Effective(missing, null, true));
        Assert.Equal(("", ""), Effective(null, null, true));
        Assert.Equal((missing, ""), Effective("  ", missing, true));
        Assert.Equal(("  ", ""), Effective(missing, "  ", true));
    }

    [Fact]
    public void EffectivePath_WithBothPolicies_MergesBySection_AndLogsTheSources()
    {
        var basePath = Policy(BaseYaml, "base.yml");
        var repoPath = Policy(RepoYaml, "repo.yml");

        var (path, log) = Effective(basePath, repoPath, true);
        string merged;
        try
        {
            merged = File.ReadAllText(path);
        }
        finally
        {
            File.Delete(path);
        }

        Assert.StartsWith(Path.Combine(Path.GetTempPath(), "eip-effective-policy-"), path);
        Assert.EndsWith(".yml", path);
        Assert.Equal(
            $"Policy overlay: merging base ({basePath}) + repo ({repoPath}).\n"
            + "  repo overrides: gate, prRisk\n"
            + "  base defaults:  " + string.Join(", ", PolicySchema.SectionNames.Where(n => n is not ("gate" or "prRisk"))),
            log);
        Assert.Equal(
            "schemaVersion: 1.0\ngate:\n  failThreshold: Minor\nsecretScan:\n  enabled: true\nbaseOnly: 1\nprRisk:\n  enabled: false\nrepoExtra:\n  a: 1\n",
            merged.Replace("\r\n", "\n"));
    }

    // --- LoadPrRisk: the loaded values ---

    private static readonly string DefaultPrRisk = JsonSerializer.Serialize(new PrRiskConfig());

    [Fact]
    public void LoadPrRisk_WithNoFileOrSection_OrUnreadableMaps_GivesTheDefaults()
    {
        Assert.Equal(DefaultPrRisk, JsonSerializer.Serialize(PolicyLoader.LoadPrRisk(Path.Combine(_dir, "nope.yml"))));
        Assert.Equal(DefaultPrRisk, JsonSerializer.Serialize(PolicyLoader.LoadPrRisk(Policy("gate: {}\n", "none.yml"))));
        Assert.Equal(DefaultPrRisk, JsonSerializer.Serialize(PolicyLoader.LoadPrRisk(Policy(PrRiskBad2, "maps.yml"))));
    }

    [Fact]
    public void LoadPrRisk_ForABadPolicy_GivesTheseValues()
    {
        var config = PolicyLoader.LoadPrRisk(Policy(PrRiskBad));

        Assert.Equal(
            """{"Enabled":true,"WarnIfChangedFilesOver":50,"WarnIfDiffLinesOver":10,"WarnIfDeletesUnderPaths":["schemas/"],"WarnIfComponentComplexityOver":1,"WarnIfConditionalLogicOver":2,"WarnIfBranchingLogicOver":3,"WarnIfCyclomaticComplexityOver":30,"WarnIfFunctionCyclomaticOver":5,"WarnIfFunctionCognitiveOver":6,"WarnIfFunctionConditionalOver":7,"WarnIfFunctionBranchingOver":8,"WarnIfDataApiDependencyFilesOver":9,"WarnIfRiskScoreOver":11,"TimeBudgetSeconds":-1,"ComponentPathIndicators":[".tsx",".jsx",".vue",".svelte","components"],"TestPathIndicators":["spec2"],"ApiPathIndicators":["api","client","controller","endpoint","contract","swagger","openapi"],"CriticalPathPrefixes":["src/"],"DimensionAnalyzersEnabled":{"FilesTouched":false,"churn":true,"TestImpact":true},"Weights":{"ComponentComplexity":0.12,"FilesTouched":0.5,"ConditionalLogic":0.12,"BranchingLogic":0.1,"CyclomaticComplexity":0.14,"DataApiDependency":0.12,"TestImpact":0.14,"RiskUnknowns":0}}""",
            JsonSerializer.Serialize(config));
    }

    // --- GetAIConfigWarnings: the texts and their order ---

    [Fact]
    public void GetAIConfigWarnings_ForABadPolicy_GivesTheseNotesInThisOrder()
    {
        Assert.Equal(
        [
            "ai.minConfidence: '1.5' is outside 0 to 1; using 1",
            "ai.timeoutSeconds: 0 is outside 1 to 600; using 60",
            "ai.responseFormat: 'XML' is not json-schema, json-object or none; using json-object",
            "ai.costPerMillionInputTokens: '-1' is negative; ignored",
            "ai.fallback: 1 entry needs a provider and a model; it is ignored",
            "ai.fallback: only the first 3 entries are used; 1 ignored",
            "ai.pathNotes: 1 entry needs a path and a note; it is ignored",
            "ai: set both costPerMillionInputTokens and costPerMillionOutputTokens to record an estimated cost; no cost is recorded",
            "ai.autofix.maxFiles: 0 is outside 1 to 20; using 1",
            "ai.autofix.maxChangedLines: 9999 is outside 1 to 800; using 800",
            "ai.autofix.lineWindow: -1 is outside 0 to 10; using 0",
            "ai.autofix.ciFiles: an empty list turns off the protection of files that a build, test or CI step runs, so an AI fix may change them; remove the key to keep the built-in list"
        ], PolicyLoader.GetAIConfigWarnings(Policy(AiBadA)));
    }

    [Fact]
    public void GetAIConfigWarnings_ForOtherBadValues_GivesThePluralAndUpperLimitNotes()
    {
        Assert.Equal(
        [
            "ai.minConfidence: '-0.5' is outside 0 to 1; using 0",
            "ai.timeoutSeconds: 601 is outside 1 to 600; using 600",
            "ai.costPerMillionInputTokens: '-1' is negative; ignored",
            "ai.costPerMillionOutputTokens: '-2' is negative; ignored",
            "ai.fallback: 2 entries need a provider and a model; they are ignored",
            "ai.pathNotes: 2 entries need a path and a note; they are ignored",
            "ai.autofix.maxFiles: 21 is outside 1 to 20; using 20",
            "ai.autofix.maxChangedLines: 0 is outside 1 to 800; using 1",
            "ai.autofix.lineWindow: 11 is outside 0 to 10; using 10",
            "ai.autofix.ciFiles: the list holds only blank entries, which turns off the protection of files that a build, test or CI step runs; remove the key to keep the built-in list"
        ], PolicyLoader.GetAIConfigWarnings(Policy(AiBadB)));
    }

    [Fact]
    public void GetAIConfigWarnings_ForEdgeValues_GivesOnlyTheCostNote_AndNothingWithoutASection()
    {
        Assert.Equal(
            ["ai: set both costPerMillionInputTokens and costPerMillionOutputTokens to record an estimated cost; no cost is recorded"],
            PolicyLoader.GetAIConfigWarnings(Policy(AiQuiet)));
        Assert.Empty(PolicyLoader.GetAIConfigWarnings(""));
        Assert.Empty(PolicyLoader.GetAIConfigWarnings(Path.Combine(_dir, "nope.yml")));
        Assert.Empty(PolicyLoader.GetAIConfigWarnings(Policy("gate: {}\n", "none.yml")));
    }

    // --- LoadCustomRules: the warnings, their order and the loaded rules ---

    [Fact]
    public void LoadCustomRules_ForABadPolicy_GivesTheseWarningsInThisOrder_AndTheseRules()
    {
        var config = PolicyLoader.LoadCustomRules(Policy(CustomBad));

        Assert.True(config.Enabled);
        Assert.Equal(
        [
            "customRules.rules[0]: expected a map; rule skipped",
            "customRules.rules[1]: id is missing; rule skipped",
            "customRules.rules[2]: id is missing; rule skipped",
            "customRules.rules[3]: id '9bad?' is not valid (start with a letter, then letters, digits, '.', '_' or '-', at most 64 characters); rule skipped",
            "customRules.rules[4] (id 'ok-1'): severity 'huge' is not Info, Minor, Major or Blocker; using Minor",
            "customRules.rules[4] (id 'ok-1'): addedLinesOnly 'maybe' is not a boolean; using true",
            "customRules.rules[4] (id 'ok-1'): replacement is not usable ('$2' names a group that the pattern does not have); the rule runs without a fix",
            "customRules.rules[5]: id 'OK-1' is used by an earlier rule; rule skipped",
            "customRules.rules[6] (id 'nopat'): pattern is missing; rule skipped",
            "customRules.rules[7] (id 'long'): pattern is longer than 500 characters; rule skipped",
            "customRules.rules[9] (id 'badre'): pattern is not a valid regular expression (InsufficientClosingParentheses); rule skipped",
            "customRules.rules[10] (id 'longglob'): a glob in include is longer than 200 characters; rule skipped",
            "customRules.rules[11] (id 'manyglobs'): exclude has more than 20 globs; rule skipped"
        ], config.Warnings);
        Assert.Equal(
        [
            "ok-1 /a(b)/ CultureInvariant, NonBacktracking include=[^src/.*\\z] exclude=[^(?:.*/)?gen/.*\\z] Minor message=\"Hi\" suggestion=\"Do it\" replacement=null addedLinesOnly=True",
            $"edge /{new string('a', CustomRuleLimits.MaxPatternLength)}/ CultureInvariant, NonBacktracking include=[] exclude=[] Blocker message=null suggestion=null replacement=null addedLinesOnly=False",
            "good.rule_2 /(?<v>\\d+)/ CultureInvariant, NonBacktracking include=[] exclude=[] Info message=null suggestion=null replacement=\"${v}\" addedLinesOnly=True"
        ], config.Rules.Select(Describe));
    }

    [Fact]
    public void LoadCustomRules_PastTheRuleCap_KeepsTheFirstRules_AndSaysSoOnce()
    {
        var config = PolicyLoader.LoadCustomRules(Policy(ManyRules()));

        Assert.Equal(CustomRuleLimits.MaxRules, config.Rules.Count);
        Assert.Equal("r50", config.Rules[^1].Id);
        Assert.Equal(["customRules.rules: more than 50 rules; the rules from number 51 onward are ignored"], config.Warnings);
    }

    [Fact]
    public void LoadCustomRules_TurnedOff_OrWithNoRules_GivesNoWarning()
    {
        var off = PolicyLoader.LoadCustomRules(Policy("customRules:\n  enabled: false\n  rules: [x]\n", "off.yml"));
        var none = PolicyLoader.LoadCustomRules(Policy("customRules:\n  enabled: true\n", "none.yml"));
        var missing = PolicyLoader.LoadCustomRules(Path.Combine(_dir, "nope.yml"));

        Assert.Equal((false, 0, 0), (off.Enabled, off.Rules.Count, off.Warnings.Count));
        Assert.Equal((true, 0, 0), (none.Enabled, none.Rules.Count, none.Warnings.Count));
        Assert.Equal((false, 0, 0), (missing.Enabled, missing.Rules.Count, missing.Warnings.Count));
    }

    // --- TryReadReplacement: the replacement or the problem ---

    public static TheoryData<string, string, bool, string, string> Replacements => new()
    {
        { "abc\r\n", "a", true, "abc", "" },
        { "", "a", true, "", "" },
        { "\n", "a", true, "", "" },
        { "a\n\n", "a", true, "a\n", "" },
        { new string('x', CustomRuleLimits.MaxReplacementLength), "a", true, new string('x', CustomRuleLimits.MaxReplacementLength), "" },
        { new string('x', CustomRuleLimits.MaxReplacementLength + 1), "a", false, "", "longer than 500 characters" },
        { string.Join("\n", Enumerable.Repeat("l", CustomRuleLimits.MaxFixLines)), "a", true, string.Join("\n", Enumerable.Repeat("l", CustomRuleLimits.MaxFixLines)), "" },
        { string.Join("\n", Enumerable.Repeat("l", CustomRuleLimits.MaxFixLines + 1)), "a", false, "", "more than 10 lines" },
        { "a\tb", "a", true, "a\tb", "" },
        { "a\u0001b", "a", false, "", "it holds a control, invisible or direction-changing character" },
        { "a\u200Bb", "a", false, "", "it holds a control, invisible or direction-changing character" },
        { "a\u202Eb", "a", false, "", "it holds a control, invisible or direction-changing character" },
        { "$$1 and $& and $", "a", true, "$$1 and $& and $", "" },
        { "$x", "a", true, "$x", "" },
        { "$`", "a", false, "", "the substitution '$`' is not supported" },
        { "$'", "a", false, "", "the substitution '$'' is not supported" },
        { "$+", "a", false, "", "the substitution '$+' is not supported" },
        { "$_", "a", false, "", "the substitution '$_' is not supported" },
        { "$1-$2", "(a)(b)", true, "$1-$2", "" },
        { "$3", "(a)(b)", false, "", "'$3' names a group that the pattern does not have" },
        { "$001", "(a)", true, "$001", "" },
        { "$0001", "(a)", false, "", "'$0001' names a group that the pattern does not have" },
        { "${1}", "(a)", true, "${1}", "" },
        { "${name}", "(?<name>a)", true, "${name}", "" },
        { "${nope}", "(?<name>a)", false, "", "a '${...}' substitution does not name a group of the pattern" },
        { "${", "(a)", false, "", "a '${...}' substitution does not name a group of the pattern" },
        { "${}", "(a)", false, "", "a '${...}' substitution does not name a group of the pattern" },
        { "${1234}", "(a)", false, "", "a '${...}' substitution does not name a group of the pattern" },
        { "${" + new string('n', 65) + "}", "(a)", false, "", "a '${...}' substitution does not name a group of the pattern" },
    };

    [Theory]
    [MemberData(nameof(Replacements))]
    public void TryReadReplacement_GivesThisReplacementOrThisProblem(string value, string pattern, bool ok, string replacement, string problem)
    {
        var read = PolicyLoader.TryReadReplacement(value, new System.Text.RegularExpressions.Regex(pattern), out var got, out var why);

        Assert.Equal((ok, replacement, problem), (read, got, why));
    }

    private static string Describe(CustomRule r) =>
        $"{r.Id} /{r.Pattern}/ {r.Pattern.Options} include=[{string.Join(",", r.Include.Select(g => g.ToString()))}] exclude=[{string.Join(",", r.Exclude.Select(g => g.ToString()))}] {r.Severity} message={JsonSerializer.Serialize(r.Message)} suggestion={JsonSerializer.Serialize(r.Suggestion)} replacement={JsonSerializer.Serialize(r.Replacement)} addedLinesOnly={r.AddedLinesOnly}";

    private static string ManyRules() =>
        "customRules:\n  rules:\n" + string.Concat(Enumerable.Range(1, CustomRuleLimits.MaxRules + 2).Select(i => $"    - {{ id: r{i}, pattern: 'x{i}' }}\n"));

    private const string PrRiskBad = """
        prRisk:
          enabled: nope
          warnIfChangedFilesOver: lots
          warnIfDiffLinesOver: 10
          warnIfDeletesUnderPaths: ['  schemas/  ', '']
          warnIfComponentComplexityOver: 1
          warnIfConditionalLogicOver: 2
          warnIfBranchingLogicOver: 3
          warnIfCyclomaticComplexityOver: 4.5
          warnIfFunctionCyclomaticOver: 5
          warnIfFunctionCognitiveOver: 6
          warnIfFunctionConditionalOver: 7
          warnIfFunctionBranchingOver: 8
          warnIfDataApiDependencyFilesOver: 9
          warnIfRiskScoreOver: 11
          timeBudgetSeconds: -1
          componentPathIndicators: []
          testPathIndicators: [spec2]
          apiPathIndicators: x
          criticalPathPrefixes: ['  src/  ']
          dimensions:
            analyzers:
              FilesTouched: { enabled: false }
              churn: on
              TestImpact: { enabled: maybe }
              '': { enabled: false }
          weights:
            filesTouched: 0.5
            testImpact: high
            riskUnknowns: 0
        """;

    private const string PrRiskBad2 = """
        prRisk:
          dimensions: [FilesTouched]
          weights: 0.3
        """;

    private const string AiBadA = """
        ai:
          minConfidence: 1.5
          timeoutSeconds: 0
          responseFormat: XML
          costPerMillionInputTokens: -1
          costPerMillionOutputTokens: 2
          fallback:
            - { provider: openai }
            - { provider: a, model: m1 }
            - { provider: b, model: m2 }
            - { provider: c, model: m3 }
            - { provider: d, model: m4 }
          pathNotes:
            - { path: src/ }
          autofix:
            enabled: true
            maxFiles: 0
            maxChangedLines: 9999
            lineWindow: -1
            ciFiles: []
        """;

    private const string AiBadB = """
        ai:
          minConfidence: -0.5
          timeoutSeconds: 601
          responseFormat: ' JSON-Schema '
          costPerMillionInputTokens: -1
          costPerMillionOutputTokens: -2
          fallback:
            - { model: m }
            - just text
          pathNotes:
            - { note: n }
            - { path: [a], note: b }
          autofix:
            enabled: true
            maxFiles: 21
            maxChangedLines: 0
            lineWindow: 11
            ciFiles: ['', ~]
        """;

    private const string AiQuiet = """
        ai:
          minConfidence: abc
          timeoutSeconds: 600
          responseFormat: none
          costPerMillionInputTokens: 1
          autofix:
            enabled: false
            maxFiles: 20
            ciFiles: []
        """;

    private static readonly string CustomBad =
        "customRules:\n  rules:\n" +
        "    - just a string\n" +
        "    - { pattern: 'x' }\n" +
        "    - { id: '  ', pattern: 'x' }\n" +
        "    - { id: '9bad\u202E', pattern: 'x' }\n" +
        "    - { id: ok-1, pattern: 'a(b)', severity: huge, addedLinesOnly: maybe, replacement: '$2', message: \"  Hi \", suggestion: 'Do it', include: ['src/**'], exclude: ['**/gen/**'] }\n" +
        "    - { id: OK-1, pattern: 'x' }\n" +
        "    - { id: nopat }\n" +
        $"    - {{ id: long, pattern: '{new string('a', CustomRuleLimits.MaxPatternLength + 1)}' }}\n" +
        $"    - {{ id: edge, pattern: '{new string('a', CustomRuleLimits.MaxPatternLength)}', severity: ' blocker ', addedLinesOnly: 'False' }}\n" +
        "    - { id: badre, pattern: '(' }\n" +
        $"    - {{ id: longglob, pattern: 'x', include: ['{new string('a', CustomRuleLimits.MaxGlobLength + 1)}'] }}\n" +
        $"    - {{ id: manyglobs, pattern: 'x', exclude: [{string.Join(", ", Enumerable.Range(1, CustomRuleLimits.MaxGlobsPerList + 1).Select(i => $"'g{i}'"))}] }}\n" +
        "    - { id: good.rule_2, pattern: '(?<v>\\d+)', severity: Info, addedLinesOnly: true, replacement: \"${v}\\r\\n\", message: '   ' }\n";
}
