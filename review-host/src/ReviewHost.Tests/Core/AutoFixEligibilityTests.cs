using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins.Autofix;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// Keeps the auto-fix eligibility rule as data (<c>review-host/policy/auto-fix-eligibility.json</c>) in step with its plain-English page
/// (<c>docs/wiki/Auto-fix-eligibility.md</c>) in both directions, and checks that every rule id the data names exists in the code or in the
/// rule catalogue <c>.github/scripts/eip-rule-explanations.json</c>. The three files are copied next to the tests by the project file; none is changed here.
/// </summary>
public class AutoFixEligibilityTests
{
    private static string Copied(params string[] parts) => Path.Combine(new[] { AppContext.BaseDirectory }.Concat(parts).ToArray());

    private static JsonElement Data() =>
        JsonDocument.Parse(File.ReadAllText(Copied("policy", "auto-fix-eligibility.json"))).RootElement.Clone();

    private static string Page() => File.ReadAllText(Copied("docs", "wiki", "Auto-fix-eligibility.md"));

    private static JsonElement Catalogue() =>
        JsonDocument.Parse(File.ReadAllText(Copied("catalogue", "eip-rule-explanations.json"))).RootElement.Clone();

    private static List<string> Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToList();

    private static List<string> AllowedIds() => Strings(Data().GetProperty("rules").GetProperty("allowedRuleIds"));

    private static IEnumerable<JsonElement> DeniedFamilies() => Data().GetProperty("rules").GetProperty("deniedFamilies").EnumerateArray();

    private static HashSet<string> Spans(string text) =>
        Regex.Matches(text, "`([^`\n]+)`").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    /// <summary>The text of a page section from its heading to the next heading of the same or a higher level.</summary>
    private static string Section(string heading)
    {
        var page = Page();
        var start = page.IndexOf("\n" + heading, StringComparison.Ordinal);
        Assert.True(start >= 0, $"the page has no section {heading}");
        var next = Regex.Match(page[(start + 1 + heading.Length)..], @"\n#{2,3} ");
        return next.Success ? page.Substring(start + 1, heading.Length + next.Index) : page[(start + 1)..];
    }

    /// <summary>The body rows of the Markdown table whose header row starts with <paramref name="header"/>, split into cells.</summary>
    private static List<string[]> TableRows(string header)
    {
        var lines = Page().Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith(header, StringComparison.Ordinal));
        Assert.True(start >= 0, $"the page has no table {header}");
        return lines.Skip(start + 2).TakeWhile(l => l.StartsWith('|'))
            .Select(l => l.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray()).ToList();
    }

    private static void AssertSameSet(IEnumerable<string> data, IEnumerable<string> page, string what) =>
        Assert.True(data.ToHashSet(StringComparer.Ordinal).SetEquals(page),
            $"{what} differ: data [{string.Join(", ", data.Order(StringComparer.Ordinal))}], page [{string.Join(", ", page.Order(StringComparer.Ordinal))}]");

    /// <summary>Every string constant of the Review Host's own assemblies: core, plugins and AI plugins.</summary>
    private static HashSet<string> CodeConstants()
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assembly in new[] { typeof(GateLogic).Assembly, typeof(PrHygieneSkill).Assembly, typeof(FixEligibility).Assembly }.Distinct())
            foreach (var type in assembly.GetTypes())
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    if (field.IsLiteral && field.FieldType == typeof(string) && field.GetRawConstantValue() is string value)
                        values.Add(value);
        return values;
    }

    private static HashSet<string> CatalogueKeys() =>
        Catalogue().GetProperty("rules").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> CatalogueFamilyPrefixes() =>
        Catalogue().GetProperty("families").EnumerateArray()
            .SelectMany(f => new[] { "rulePrefix", "idPrefix" }.Where(k => f.TryGetProperty(k, out _)).Select(k => f.GetProperty(k).GetString()!))
            .ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void Data_HasItsKindAndSchemaVersion()
    {
        var data = Data();
        Assert.Equal("eip-auto-fix-eligibility", data.GetProperty("kind").GetString());
        Assert.Equal("1.0", data.GetProperty("schemaVersion").GetString());
    }

    [Fact]
    public void AllowedSeverities_AreInfoAndMinor_WithAFileAndLine_AndArePageWords()
    {
        var severity = Data().GetProperty("severity");
        var allowed = Strings(severity.GetProperty("allowed"));
        Assert.Equal(new[] { nameof(Severity.Info), nameof(Severity.Minor) }, allowed);
        Assert.True(severity.GetProperty("requiresFileAndLine").GetBoolean());
        var spans = Spans(Section("### 1."));
        Assert.All(allowed.Append("requiresFileAndLine"), s => Assert.Contains(s, spans));
    }

    [Fact]
    public void AllowedRuleIds_AgreeWithThePage()
    {
        var ids = AllowedIds();
        var section = Section("### 2.");
        const string none = "No finding id is allowed today.";
        if (ids.Count == 0)
        {
            Assert.Contains(none, section);
            Assert.Contains("Nothing is eligible today", Data().GetProperty("rules").GetProperty("allowedRuleIdsNote").GetString());
            return;
        }
        // Once an id is allowed, the page lists the allowed ids in a table whose header starts with "| Allowed finding id |".
        Assert.DoesNotContain(none, section);
        AssertSameSet(ids, TableRows("| Allowed finding id |").Select(r => r[0].Trim('`')), "allowed ids");
    }

    [Fact]
    public void EveryAllowedRuleId_IsAConstantInTheCode_AndHasACatalogueEntry()
    {
        // The list may be empty (nothing is eligible today); every id that is listed must exist.
        var constants = CodeConstants();
        var keys = CatalogueKeys();
        var ids = AllowedIds();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        foreach (var id in ids)
        {
            Assert.True(constants.Contains(id), $"{id} is not a string constant of the Review Host");
            Assert.True(keys.Contains(id), $"{id} has no entry in eip-rule-explanations.json");
        }
    }

    [Fact]
    public void TheCandidateIds_OnThePage_AreRealIds()
    {
        var constants = CodeConstants();
        var keys = CatalogueKeys();
        var candidates = Regex.Matches(Section("### 2."), @"\*\*Candidates, not allowed\.\*\*[^\n]*").Single().Value;
        var ids = Spans(candidates).Where(s => s.StartsWith("PrHygiene-", StringComparison.Ordinal)).ToList();
        Assert.Equal(7, ids.Count);
        Assert.All(ids, id => Assert.True(constants.Contains(id) && keys.Contains(id), id));
    }

    [Fact]
    public void NoAllowedRuleId_FallsInADeniedFamily()
    {
        var prefixes = DeniedFamilies().SelectMany(f => Strings(f.GetProperty("prefixes"))).ToList();
        foreach (var id in AllowedIds())
            Assert.DoesNotContain(prefixes, p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DeniedFamilies_EqualThePageTable_ByNamePrefixesAndCategories()
    {
        var rows = TableRows("| Family |").ToDictionary(r => r[0].Trim('`'), r => (Prefixes: Spans(r[1]), Categories: Spans(r[2])));
        var families = DeniedFamilies().ToList();
        AssertSameSet(families.Select(f => f.GetProperty("name").GetString()!), rows.Keys, "family names");
        foreach (var family in families)
        {
            var name = family.GetProperty("name").GetString()!;
            AssertSameSet(Strings(family.GetProperty("prefixes")), rows[name].Prefixes, $"prefixes of {name}");
            AssertSameSet(Strings(family.GetProperty("categories")), rows[name].Categories, $"categories of {name}");
        }
        Assert.Superset(new HashSet<string> { "security", "secrets", "licence", "dependency", "architecture", "ai-inventory", "policy" }, rows.Keys.ToHashSet());
    }

    [Fact]
    public void EveryDeniedPrefix_StartsARealRuleId()
    {
        var known = CodeConstants().Concat(CatalogueKeys()).ToList();
        var familyPrefixes = CatalogueFamilyPrefixes();
        foreach (var prefix in DeniedFamilies().SelectMany(f => Strings(f.GetProperty("prefixes"))))
            Assert.True(familyPrefixes.Contains(prefix) || known.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)),
                $"no rule id in the code or the catalogue starts with {prefix}");
    }

    [Fact]
    public void DeniedGlobsAndFolders_EqualThePageTable()
    {
        var paths = Data().GetProperty("paths");
        var rows = TableRows("| Kind | Denied globs | Denied folders |");
        AssertSameSet(Strings(paths.GetProperty("deniedGlobs")), rows.SelectMany(r => Spans(r[1])), "denied globs");
        AssertSameSet(Strings(paths.GetProperty("deniedSegments")), rows.SelectMany(r => Spans(r[2])), "denied folders");
        Assert.Superset(new HashSet<string> { "node_modules", "vendor", "third_party", "third-party", "migrations", "migrate", "dist", "build", "bin", "obj" },
            Strings(paths.GetProperty("deniedSegments")).ToHashSet());
        Assert.Contains("**/alembic/versions/**", Strings(paths.GetProperty("deniedGlobs")));
        Assert.Contains("**/*_pb2_grpc.py", Strings(paths.GetProperty("deniedGlobs")));
    }

    [Fact]
    public void PeopleOnlyParts_EqualThePage()
    {
        var people = Strings(Data().GetProperty("paths").GetProperty("peopleOnlySegmentContains"));
        Assert.Equal(new[] { "auth", "security", "crypto", "secret", "credential", "password" }, people);
        var rule = Section("### 4.").Split("\n\n")[1];
        AssertSameSet(people, Spans(rule), "people-only parts");
    }

    [Fact]
    public void PathMatching_IsSpelledOutInTheData()
    {
        var match = Data().GetProperty("paths").GetProperty("match").GetString()!;
        Assert.Contains("deniedSegments", match);
        Assert.Contains("peopleOnlySegmentContains", match);
        Assert.Contains("any letter case", match);
    }

    [Fact]
    public void Fixer_IsKeptApartFromTheTester_AndNeverMerges_AsThePageSays()
    {
        var fixer = Data().GetProperty("fixer");
        foreach (var key in new[] { "testerIsNotFixer", "isolatedCopy", "buildMustPass", "testsMustPass" })
            Assert.True(fixer.GetProperty(key).GetBoolean(), key);
        Assert.False(fixer.GetProperty("autoMerge").GetBoolean());
        var keysOnPage = Spans(Section("### 5.")).Where(s => Regex.IsMatch(s, "^[a-z]+[A-Z][A-Za-z]*$"));
        AssertSameSet(fixer.EnumerateObject().Select(p => p.Name), keysOnPage, "fixer keys");
    }

    [Fact]
    public void Page_SaysThereIsNoAutoFixModeToday_WhoCanWidenIt_AndLinksTheData()
    {
        var page = Page();
        Assert.Contains("EIP has no auto-fix mode today", page);
        Assert.Contains("](../../review-host/policy/auto-fix-eligibility.json)", page);
        Assert.Contains("widened only on evidence", page);
        Assert.Contains("never from the pull request's head", page);
        Assert.Contains("this rule only adds limits", page);
    }
}
