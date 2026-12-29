using System.Reflection;
using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using YamlDotNet.Serialization;

namespace ReviewHost.Tests.Core;

/// <summary>
/// Characterisation tests: what <see cref="PolicyLoader.LoadArchitecture"/>, <see cref="PolicyLoader.LoadSecretScan"/>,
/// <see cref="PolicyLoader.LoadAdvisoryOnlyPluginNames"/>, <see cref="PolicyLoader.LoadCrossRepo"/>, the <c>prHygiene.overrides</c> and
/// <c>prHygiene.scope</c> readers of <see cref="PolicyLoader.LoadPrHygiene"/> and the <c>ai.systemPromptOverrides</c> reader of
/// <see cref="PolicyLoader.LoadAIConfig"/> give for deliberately bad and edge-case inputs, and what <see cref="PolicyLoader.TryReadReplacement"/> gives
/// at the 64-character limit of a <c>${name}</c> group: the warning texts and their order, every loaded value and every default. They pin the behaviour
/// so that a change to how these functions are organised cannot change it.
/// </summary>
public class PolicyLoaderLastSplitSnapshotTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-last-split-snapshot-{Guid.NewGuid():N}");

    public PolicyLoaderLastSplitSnapshotTests() => Directory.CreateDirectory(_dir);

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

    private string Missing => Path.Combine(_dir, "missing.yml");

    private static string Json(object value) => JsonSerializer.Serialize(value);

    // --- LoadArchitecture ---

    private static readonly string DefaultArchitecture = Json(new ArchitectureConfig());

    [Fact]
    public void LoadArchitecture_WithNoFileOrSection_GivesTheDefaults()
    {
        Assert.Equal("""{"ForbiddenDependencies":[],"MatchMode":0,"Warnings":[]}""", DefaultArchitecture);
        Assert.Equal(DefaultArchitecture, Json(PolicyLoader.LoadArchitecture(Missing)));
        Assert.Equal(DefaultArchitecture, Json(PolicyLoader.LoadArchitecture(Policy("gate: {}\n", "none.yml"))));
        Assert.Equal(DefaultArchitecture, Json(PolicyLoader.LoadArchitecture(Policy("architecture:\n", "empty.yml"))));
    }

    [Fact]
    public void LoadArchitecture_ForABadPolicy_GivesTheseRulesAndThisWarning()
    {
        var config = PolicyLoader.LoadArchitecture(Policy("""
            architecture:
              matchMode: "  Graph\u202E "
              forbiddenDependencies:
                - { fromPathPrefix: src/web/, toPrefix: src/db/ }
                - { fromPrefix: src/a/, forbiddenTextPattern: "import b" }
                - { from: src/c/, to: src/d/ }
                - { fromPathPrefix: "", fromPrefix: src/e/, to: x }
                - { fromPathPrefix: src/f/, toPrefix: "  " }
                - { fromPathPrefix: src/g/ }
                - just-a-string
                - { fromPathPrefix: src/h/, fromPrefix: src/z/, toPrefix: src/i/, forbiddenTextPattern: y, to: other }
            """));

        Assert.Equal(
            """{"ForbiddenDependencies":[{"FromPrefix":"src/web/","ToPrefix":"src/db/"},{"FromPrefix":"src/a/","ToPrefix":"import b"},{"FromPrefix":"src/c/","ToPrefix":"src/d/"},{"FromPrefix":"src/h/","ToPrefix":"src/i/"}],"MatchMode":0,"Warnings":["architecture.matchMode: \u0027  Graph? \u0027 is not substring or imports; using substring"]}""",
            Json(config));
    }

    [Fact]
    public void LoadArchitecture_ReadsTheMatchMode_AndKeepsIt_WhenThereAreNoRules()
    {
        Assert.Equal("""{"ForbiddenDependencies":[],"MatchMode":1,"Warnings":[]}""", Json(PolicyLoader.LoadArchitecture(Policy("architecture:\n  matchMode: ' IMPORTS '\n", "a.yml"))));
        Assert.Equal("""{"ForbiddenDependencies":[],"MatchMode":0,"Warnings":[]}""", Json(PolicyLoader.LoadArchitecture(Policy("architecture:\n  matchMode: Substring\n  forbiddenDependencies: []\n", "b.yml"))));
        Assert.Equal("""{"ForbiddenDependencies":[],"MatchMode":0,"Warnings":[]}""", Json(PolicyLoader.LoadArchitecture(Policy("architecture:\n  matchMode: '   '\n  forbiddenDependencies: text\n", "c.yml"))));
        Assert.Equal(
            """{"ForbiddenDependencies":[],"MatchMode":0,"Warnings":["architecture.matchMode: \u0027System.Collections.Generic.List\u00601[System...\u0027 is not substring or imports; using substring"]}""",
            Json(PolicyLoader.LoadArchitecture(Policy("architecture:\n  matchMode: [imports]\n  forbiddenDependencies:\n    - { from: '', to: x }\n", "d.yml"))));
    }

    // --- LoadSecretScan: security-relevant, so every pattern, default and cap is pinned ---

    [Fact]
    public void LoadSecretScan_WithNoFileOrSection_GivesTheDefaults_OnAtBlocker()
    {
        const string defaults = """{"Enabled":true,"Severity":3,"Patterns":[],"ExcludePaths":[],"Warnings":[]}""";
        Assert.Equal(defaults, Json(new SecretScanConfig()));
        Assert.Equal(defaults, Json(PolicyLoader.LoadSecretScan(Missing)));
        Assert.Equal(defaults, Json(PolicyLoader.LoadSecretScan(Policy("gate: {}\n", "none.yml"))));
        Assert.Equal(defaults, Json(PolicyLoader.LoadSecretScan(Policy("secretScan:\n", "null.yml"))));
        Assert.Equal(defaults, Json(PolicyLoader.LoadSecretScan(Policy("secretScan: {}\n", "empty.yml"))));
        Assert.Equal(defaults, Json(PolicyLoader.LoadSecretScan(Policy("secretScan:\n  enabled: maybe\n  severity: nonsense\n  patterns: text\n  excludePaths: text\n", "unusable.yml"))));
    }

    [Fact]
    public void LoadSecretScan_ForABadPolicy_KeepsEveryPatternWithAnIdAndARegex_AndGivesTheseWarningsInThisOrder()
    {
        var longGlob = new string('g', CustomRuleLimits.MaxGlobLength + 1);
        var config = PolicyLoader.LoadSecretScan(Policy($$"""
            secretScan:
              enabled: maybe
              severity: major
              patterns:
                - { id: aws, regex: 'AKIA[0-9A-Z]{16}' }
                - { id: gh, regex: 'ghp_[A-Za-z0-9]{36}', severity: minor, description: A GitHub token }
                - { id: bad-sev, regex: 'x', severity: "crit\u200Bical" }
                - { id: num-sev, regex: 'y', severity: '1' }
                - { id: big-sev, regex: 'z', severity: '9' }
                - { regex: 'no-id' }
                - { id: no-regex }
                - plain-string
                - { id: '', regex: '' }
                - { id: dup, regex: 'a' }
                - { id: dup, regex: 'b', severity: ' INFO ', description: '' }
              excludePaths: ['  fixtures/**  ', '', '{{longGlob}}', 'docs/*.md']
            """));

        Assert.Equal(
            """{"Enabled":true,"Severity":2,"Patterns":[{"Id":"aws","Regex":"AKIA[0-9A-Z]{16}","Severity":null,"Description":null},{"Id":"gh","Regex":"ghp_[A-Za-z0-9]{36}","Severity":1,"Description":"A GitHub token"},{"Id":"bad-sev","Regex":"x","Severity":null,"Description":null},{"Id":"num-sev","Regex":"y","Severity":1,"Description":null},{"Id":"big-sev","Regex":"z","Severity":null,"Description":null},{"Id":"","Regex":"","Severity":null,"Description":null},{"Id":"dup","Regex":"a","Severity":null,"Description":null},{"Id":"dup","Regex":"b","Severity":0,"Description":""}],"ExcludePaths":["fixtures/**","docs/*.md"],"Warnings":["secretScan.patterns[2].severity: \u0027crit?ical\u0027 is not Info, Minor, Major or Blocker; the pattern uses secretScan.severity","secretScan.patterns[4].severity: \u00279\u0027 is not Info, Minor, Major or Blocker; the pattern uses secretScan.severity","secretScan.excludePaths: a glob longer than 200 characters is ignored"]}""",
            Json(config));
    }

    [Fact]
    public void LoadSecretScan_TakesTheSectionSeverityAsEnumParsing_AndCapsTheExcludePaths()
    {
        var globs = string.Concat(Enumerable.Range(1, PathExclusion.MaxGlobs + 2).Select(i => $"    - 'p{i}/**'\n"));
        var config = PolicyLoader.LoadSecretScan(Policy("secretScan:\n  enabled: off\n  severity: '7'\n  excludePaths:\n" + globs));

        Assert.False(config.Enabled);
        Assert.Equal((Severity)7, config.Severity);
        Assert.Empty(config.Patterns);
        Assert.Equal(Enumerable.Range(1, PathExclusion.MaxGlobs).Select(i => $"p{i}/**"), config.ExcludePaths);
        Assert.Equal(["secretScan.excludePaths: more than 100 globs; the globs from number 101 onward are ignored"], config.Warnings);

        Assert.Equal(Severity.Info, PolicyLoader.LoadSecretScan(Policy("secretScan:\n  severity: info\n  enabled: 'YES'\n", "info.yml")).Severity);
        Assert.Equal(Severity.Blocker, PolicyLoader.LoadSecretScan(Policy("secretScan:\n  severity: ''\n", "blank.yml")).Severity);
        Assert.True(PolicyLoader.LoadSecretScan(Policy("secretScan:\n  enabled: ~\n", "nullenabled.yml")).Enabled);
        Assert.False(PolicyLoader.LoadSecretScan(Policy("secretScan:\n  enabled: 0\n", "zero.yml")).Enabled);
    }

    [Fact]
    public void LoadSecretScan_OfTheBasePolicy_KeepsEveryPatternOfTheFile_InOrder_WithItsRegexSeverityAndDescription()
    {
        var basePolicy = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");
        var root = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object>>(File.ReadAllText(basePolicy));
        var section = (Dictionary<object, object>)root["secretScan"];
        var expected = ((List<object>)section["patterns"]).Cast<Dictionary<object, object>>()
            .Select(d => (Id: (string)d["id"], Regex: (string)d["regex"], Severity: Enum.Parse<Severity>((string)d["severity"], ignoreCase: true), Description: (string)d["description"]))
            .ToList();

        var config = PolicyLoader.LoadSecretScan(basePolicy);

        Assert.True(expected.Count >= 20, $"the base policy has {expected.Count} patterns");
        Assert.Equal(expected, config.Patterns.Select(p => (p.Id, p.Regex, p.Severity ?? (Severity)(-1), p.Description ?? "")).ToList());
        Assert.True(config.Enabled);
        Assert.Equal(Severity.Blocker, config.Severity);
        Assert.Empty(config.ExcludePaths);
        Assert.Empty(config.Warnings);
    }

    // --- LoadAdvisoryOnlyPluginNames ---

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_WithNoFileOrSection_IsEmpty_AndIgnoresLetterCase()
    {
        var none = PolicyLoader.LoadAdvisoryOnlyPluginNames(Missing);
        Assert.Empty(none);
        Assert.Empty(PolicyLoader.LoadAdvisoryOnlyPluginNames(Policy("gate: {}\n", "none.yml")));
        Assert.Empty(PolicyLoader.LoadAdvisoryOnlyPluginNames(Policy("plugins:\n", "null.yml")));
        Assert.Equal(StringComparer.OrdinalIgnoreCase, ((HashSet<string>)none).Comparer);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, ((HashSet<string>)PolicyLoader.LoadAdvisoryOnlyPluginNames(Policy("plugins:\n  x: 1\n", "x.yml"))).Comparer);
    }

    [Fact]
    public void LoadAdvisoryOnlyPluginNames_ForABadPolicy_GivesTheseNames()
    {
        var names = PolicyLoader.LoadAdvisoryOnlyPluginNames(Policy("""
            plugins:
              AICodeReview: { advisoryOnly: false }
              reasoningstub: { enabled: false }
              ReasoningStub: true
              Architecture: { advisoryOnly: true }
              SecretScan: { advisoryOnly: false }
              PrRisk: { advisoryOnly: ' Yes ' }
              CustomRules: { advisoryOnly: maybe }
              TestExpectation: {}
              Hygiene: advisoryOnly
              "  ": { advisoryOnly: true }
              ~: { advisoryOnly: true }
              ARCHITECTURE: { advisoryOnly: on }
            """));

        Assert.Equal(["AICodeReview", "reasoningstub", "Architecture", "PrRisk", "~"], names.ToArray());
        Assert.Contains("aicodereview", names);
    }

    // --- LoadCrossRepo ---

    [Fact]
    public void LoadCrossRepo_WithNoFileOrSection_GivesTheDefaults_Off()
    {
        const string defaults = """{"Enabled":false,"ForbiddenCrossings":[]}""";
        Assert.Equal(defaults, Json(new CrossRepoConfig()));
        Assert.Equal(defaults, Json(PolicyLoader.LoadCrossRepo(Missing)));
        Assert.Equal(defaults, Json(PolicyLoader.LoadCrossRepo(Policy("gate: {}\n", "none.yml"))));
        Assert.Equal(defaults, Json(PolicyLoader.LoadCrossRepo(Policy("crossRepo:\n  enabled: maybe\n  forbiddenCrossings: text\n", "bad.yml"))));
    }

    [Fact]
    public void LoadCrossRepo_ForABadPolicy_KeepsTheCrossingsWithBothEnds()
    {
        var config = PolicyLoader.LoadCrossRepo(Policy("""
            crossRepo:
              enabled: yes
              repositories: [acme-co/acme-orders-web]
              forbiddenCrossings:
                - { fromLayer: web, toLayer: db }
                - { fromPrefix: a/, toPrefix: b/ }
                - { fromLayer: web, toPrefix: b/, fromPrefix: '  ', toLayer: '' }
                - { fromLayer: ' ', fromPrefix: '', toLayer: db }
                - { fromLayer: web }
                - { toPrefix: b/ }
                - nope
                - { fromPrefix: c/, toLayer: api, extra: 1 }
            """));

        Assert.Equal(
            """{"Enabled":true,"ForbiddenCrossings":[{"FromLayer":"web","ToLayer":"db","FromPrefix":null,"ToPrefix":null},{"FromLayer":null,"ToLayer":null,"FromPrefix":"a/","ToPrefix":"b/"},{"FromLayer":"web","ToLayer":"","FromPrefix":"  ","ToPrefix":"b/"},{"FromLayer":null,"ToLayer":"api","FromPrefix":"c/","ToPrefix":null}]}""",
            Json(config));
    }

    // --- prHygiene.overrides (ReadOverridesRule) ---

    private (string Overrides, string Warnings) Overrides(string body, string name)
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  overrides:\n" + body, name));
        return (Json(config.Overrides), string.Join("\n", config.Warnings));
    }

    [Fact]
    public void Overrides_WithNoKeys_OrUnusableLists_AreOffWithNothingAllowed()
    {
        const string off = """{"Enabled":false,"Checks":[],"AllowedUsers":[]}""";
        Assert.Equal(off, Json(new PrOverridesRule()));
        Assert.Equal((off, ""), Overrides("    enabled: maybe\n", "a.yml"));
        Assert.Equal((off, ""), Overrides("    checks: title\n    allowedUsers: octocat\n", "b.yml"));
        Assert.Equal(off, Json(PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  overrides: text\n", "c.yml")).Overrides));
    }

    [Fact]
    public void Overrides_ForABadPolicy_GiveTheseValuesAndTheseWarningsInThisOrder()
    {
        var users = string.Join(", ", Enumerable.Range(1, 19).Select(i => $"user{i}")) + ", 'bad user', user20, user21, user22";
        var (overrides, warnings) = Overrides($"    enabled: on\n    checks: [Title, ' Linked-Work\u200BItem ', title, nope, '', ~, SCOPE]\n    allowedUsers: [{users}]\n", "bad.yml");

        Assert.Equal(
            """{"Enabled":true,"Checks":["title","linked-work-item","scope"],"AllowedUsers":["user1","user2","user3","user4","user5","user6","user7","user8","user9","user10","user11","user12","user13","user14","user15","user16","user17","user18","user19","user20"]}""",
            overrides);
        Assert.Equal(
            """
            prHygiene.overrides.checks[3]: 'nope' is not a pre-merge check id (title, description, linked-work-item, linked-issue, scope, docstrings); ignored
            prHygiene.overrides.checks[4]: '' is not a pre-merge check id (title, description, linked-work-item, linked-issue, scope, docstrings); ignored
            prHygiene.overrides.checks[5]: '' is not a pre-merge check id (title, description, linked-work-item, linked-issue, scope, docstrings); ignored
            prHygiene.overrides.allowedUsers[19]: 'bad user' is not a GitHub login; ignored
            prHygiene.overrides.allowedUsers: more than 20 logins; the later entries are ignored
            """.Replace("\r\n", "\n"),
            warnings);
    }

    [Fact]
    public void Overrides_AtTheLoginCap_GiveNoCapWarning()
    {
        var users = string.Join(", ", Enumerable.Range(1, PrHygieneLimits.MaxOverrideAllowedUsers).Select(i => $"u{i}"));
        var (overrides, warnings) = Overrides($"    allowedUsers: [{users}, '', '-bad']\n", "cap.yml");

        Assert.Equal(
            """{"Enabled":false,"Checks":[],"AllowedUsers":["u1","u2","u3","u4","u5","u6","u7","u8","u9","u10","u11","u12","u13","u14","u15","u16","u17","u18","u19","u20"]}""",
            overrides);
        Assert.Equal("prHygiene.overrides.allowedUsers: more than 20 logins; the later entries are ignored", warnings);
        Assert.Equal(
            ("""{"Enabled":false,"Checks":[],"AllowedUsers":["u1"]}""", "prHygiene.overrides.allowedUsers[1]: '' is not a GitHub login; ignored\nprHygiene.overrides.allowedUsers[2]: '-bad' is not a GitHub login; ignored"),
            Overrides("    allowedUsers: [u1, '', '-bad']\n", "few.yml"));
    }

    // --- prHygiene.scope (ReadScopeRule) ---

    private (string Scope, string Warnings) Scope(string body, string name)
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  scope:\n    mode: warning\n" + body, name));
        return (Json(config.Scope), string.Join("\n", config.Warnings));
    }

    [Fact]
    public void Scope_WithOnlyAMode_GivesTheDefaults()
    {
        Assert.Equal(
            ("""{"Enabled":true,"Mode":1,"Heading":"Scope","UseDescription":true,"UseLinkedIssue":true,"AlwaysInScope":["**/*.md","**/packages.lock.json","**/package-lock.json"],"RequireDeclared":false,"MaxFiles":10,"Severity":1}""", ""),
            Scope("", "defaults.yml"));
        Assert.Equal(
            ("""{"Enabled":true,"Mode":1,"Heading":"Scope","UseDescription":true,"UseLinkedIssue":true,"AlwaysInScope":["**/*.md","**/packages.lock.json","**/package-lock.json"],"RequireDeclared":false,"MaxFiles":10,"Severity":1}""", ""),
            Scope("    maxFiles: ~\n", "nullmax.yml"));
    }

    [Fact]
    public void Scope_ForABadPolicy_GivesTheseValuesAndTheseWarningsInThisOrder()
    {
        var (scope, warnings) = Scope("""
                heading: "  "
                sources: [Description, bogus, '', ~]
                alwaysInScope: ['  docs/**  ', '', "\u200Bsrc/gen/**"]
                maxFiles: 0
                requireDeclared: yes
                severity: major

            """, "bad.yml");

        Assert.Equal(
            """{"Enabled":true,"Mode":1,"Heading":"Scope","UseDescription":true,"UseLinkedIssue":false,"AlwaysInScope":["docs/**","src/gen/**"],"RequireDeclared":true,"MaxFiles":10,"Severity":2}""",
            scope);
        Assert.Equal(
            """
            prHygiene.scope.heading: not a heading of 1 to 80 characters; using 'Scope'
            prHygiene.scope.sources: 'bogus' is not description or linkedIssue; ignored
            prHygiene.scope.sources: '' is not description or linkedIssue; ignored
            prHygiene.scope.sources: '' is not description or linkedIssue; ignored
            prHygiene.scope.maxFiles: '0' is not a whole number from 1 to 100; using 10
            """.Replace("\r\n", "\n"),
            warnings);
    }

    [Fact]
    public void Scope_ForOtherBadValues_GivesTheseValuesAndTheseWarningsInThisOrder()
    {
        var (scope, warnings) = Scope($"    heading: '{new string('h', 81)}'\n    sources: [bogus]\n    alwaysInScope: text\n    maxFiles: lots\n    severity: huge\n", "other.yml");

        Assert.Equal(
            """{"Enabled":true,"Mode":1,"Heading":"Scope","UseDescription":true,"UseLinkedIssue":true,"AlwaysInScope":[],"RequireDeclared":false,"MaxFiles":10,"Severity":1}""",
            scope);
        Assert.Equal(
            """
            prHygiene.scope.heading: not a heading of 1 to 80 characters; using 'Scope'
            prHygiene.scope.sources: 'bogus' is not description or linkedIssue; ignored
            prHygiene.scope.sources: no usable source; using description and linkedIssue
            prHygiene.scope.maxFiles: 'lots' is not a whole number from 1 to 100; using 10
            prHygiene.scope.severity: 'huge' is not Info, Minor, Major or Blocker; using Minor
            """.Replace("\r\n", "\n"),
            warnings);
    }

    [Fact]
    public void Scope_WithABadAlwaysInScopeGlobAndABadMaxFiles_GivesTheAlwaysInScopeWarningFirst()
    {
        var (scope, warnings) = Scope($"    alwaysInScope: ['', '{new string('g', CustomRuleLimits.MaxGlobLength + 1)}']\n    maxFiles: 0\n", "both.yml");

        Assert.Equal(
            """{"Enabled":true,"Mode":1,"Heading":"Scope","UseDescription":true,"UseLinkedIssue":true,"AlwaysInScope":[],"RequireDeclared":false,"MaxFiles":10,"Severity":1}""",
            scope);
        Assert.Equal(
            """
            prHygiene.scope.alwaysInScope: a glob longer than 200 characters is ignored
            prHygiene.scope.maxFiles: '0' is not a whole number from 1 to 100; using 10
            """.Replace("\r\n", "\n"),
            warnings);
    }

    [Fact]
    public void Scope_ForGoodEdgeValues_KeepsThem()
    {
        Assert.Equal(
            ("""{"Enabled":true,"Mode":1,"Heading":"In \u0026 out","UseDescription":false,"UseLinkedIssue":true,"AlwaysInScope":[],"RequireDeclared":false,"MaxFiles":100,"Severity":1}""", ""),
            Scope("    heading: \"  In \\u200B& out  \"\n    sources: [' LINKEDISSUE ']\n    alwaysInScope: []\n    maxFiles: 100\n", "good.yml"));
        Assert.Equal(
            ("""{"Enabled":true,"Mode":1,"Heading":"hhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhhh","UseDescription":true,"UseLinkedIssue":true,"AlwaysInScope":["**/*.md","**/packages.lock.json","**/package-lock.json"],"RequireDeclared":false,"MaxFiles":1,"Severity":1}""", "prHygiene.scope.sources: no usable source; using description and linkedIssue"),
            Scope($"    heading: '{new string('h', 80)}'\n    sources: text\n    maxFiles: 1\n", "edge.yml"));
    }

    // --- ai.systemPromptOverrides (GetStringDictionary) ---

    [Fact]
    public void SystemPromptOverrides_WithNoKeyOrNoMap_AreEmpty()
    {
        Assert.Empty(PolicyLoader.LoadAIConfig(Policy("ai:\n  enabled: false\n", "absent.yml")).SystemPromptOverrides);
        Assert.Empty(PolicyLoader.LoadAIConfig(Policy("ai:\n  systemPromptOverrides:\n", "null.yml")).SystemPromptOverrides);
        Assert.Empty(PolicyLoader.LoadAIConfig(Policy("ai:\n  systemPromptOverrides: text\n", "text.yml")).SystemPromptOverrides);
        Assert.Empty(PolicyLoader.LoadAIConfig(Policy("ai:\n  systemPromptOverrides: [a, b]\n", "list.yml")).SystemPromptOverrides);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, ((Dictionary<string, string>)PolicyLoader.LoadAIConfig(Policy("ai:\n  systemPromptOverrides: text\n", "text2.yml")).SystemPromptOverrides).Comparer);
        Assert.Equal(EqualityComparer<string>.Default, ((Dictionary<string, string>)PolicyLoader.LoadAIConfig(Policy("ai:\n  systemPromptOverrides:\n", "null2.yml")).SystemPromptOverrides).Comparer);
    }

    [Fact]
    public void SystemPromptOverrides_ForABadMap_GiveTheseEntries()
    {
        var overrides = PolicyLoader.LoadAIConfig(Policy("""
            ai:
              systemPromptOverrides:
                " Security ": be strict
                security: later wins
                "": dropped
                "  ": dropped too
                num: 5
                nul: ~
                list: [a]
                ~: no key
            """)).SystemPromptOverrides;

        Assert.Equal(
            "Security=later wins|num=5|nul=|list=System.Collections.Generic.List`1[System.Object]|~=no key",
            string.Join("|", overrides.Select(kv => $"{kv.Key}={kv.Value}")));
        Assert.Equal("later wins", overrides["SECURITY"]);
    }

    [Fact]
    public void GetStringDictionary_OfAStringKeyedMap_TrimsTheKeys_AndIgnoresLetterCase()
    {
        var method = typeof(PolicyLoader).GetMethod("GetStringDictionary", BindingFlags.NonPublic | BindingFlags.Static)!;
        var nested = new Dictionary<string, object> { [" Review "] = "one", ["review"] = "two", [""] = "x", ["  "] = "y", ["n"] = null!, ["k"] = 7 };
        var dict = new Dictionary<object, object> { ["map"] = nested, ["none"] = null! };

        var result = (IReadOnlyDictionary<string, string>)method.Invoke(null, [dict, "map"])!;

        Assert.Equal("Review=two|n=|k=7", string.Join("|", result.Select(kv => $"{kv.Key}={kv.Value}")));
        Assert.Equal(StringComparer.OrdinalIgnoreCase, ((Dictionary<string, string>)result).Comparer);
        Assert.Empty((IReadOnlyDictionary<string, string>)method.Invoke(null, [dict, "none"])!);
        Assert.Empty((IReadOnlyDictionary<string, string>)method.Invoke(null, [dict, "absent"])!);
    }

    // --- TryReadReplacement: the 64-character limit of a ${name} group ---

    [Theory]
    [InlineData(64, true, "")]
    [InlineData(65, false, "a '${...}' substitution does not name a group of the pattern")]
    public void TryReadReplacement_TakesAGroupNameOfAtMost64Characters_ThatThePatternHas(int length, bool ok, string problem)
    {
        var name = "g" + new string('n', length - 1);
        var value = "${" + name + "}";
        var pattern = new System.Text.RegularExpressions.Regex($"(?<{name}>a)");

        var read = PolicyLoader.TryReadReplacement(value, pattern, out var got, out var why);

        Assert.Equal((ok, ok ? value : "", problem), (read, got, why));
    }
}
