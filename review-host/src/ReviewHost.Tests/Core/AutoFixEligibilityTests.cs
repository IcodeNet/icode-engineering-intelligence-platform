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
/// (<c>docs/wiki/Auto-fix-eligibility.md</c>), and checks that every rule id the data names exists in the code or in the rule catalogue
/// <c>.github/scripts/eip-rule-explanations.json</c>. The three files are copied next to the tests by the project file; none is changed here.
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

    /// <summary>Every text in backticks on the page.</summary>
    private static HashSet<string> CodeSpans() =>
        Regex.Matches(Page(), "`([^`\n]+)`").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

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
        var spans = CodeSpans();
        Assert.All(allowed.Append("requiresFileAndLine"), s => Assert.Contains(s, spans));
    }

    [Fact]
    public void AllowedRuleIds_AreExactlyTheIdsInThePageTable()
    {
        // The first table after "### 2." lists the allowed ids, one per row, in the first column.
        var page = Page();
        var start = page.IndexOf("### 2.", StringComparison.Ordinal);
        Assert.True(start >= 0, "the page has no section 2");
        var section = page[start..];
        var tableEnd = section.IndexOf("\n\n", section.IndexOf("\n|", StringComparison.Ordinal), StringComparison.Ordinal);
        var table = section[..tableEnd];
        var rows = Regex.Matches(table, @"^\| `([^`]+)` \|", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(AllowedIds().OrderBy(x => x, StringComparer.Ordinal), rows.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void EveryAllowedRuleId_IsAConstantInTheCode_AndHasACatalogueEntry()
    {
        var constants = CodeConstants();
        var keys = CatalogueKeys();
        var ids = AllowedIds();
        Assert.NotEmpty(ids);
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        foreach (var id in ids)
        {
            Assert.True(constants.Contains(id), $"{id} is not a string constant of the Review Host");
            Assert.True(keys.Contains(id), $"{id} has no entry in eip-rule-explanations.json");
        }
    }

    [Fact]
    public void NoAllowedRuleId_FallsInADeniedFamily()
    {
        var prefixes = DeniedFamilies().SelectMany(f => Strings(f.GetProperty("prefixes"))).ToList();
        foreach (var id in AllowedIds())
            Assert.DoesNotContain(prefixes, p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EveryDeniedFamily_IsOnThePage_AndEachPrefixNamesARealRule()
    {
        var spans = CodeSpans();
        var known = CodeConstants().Concat(CatalogueKeys()).ToList();
        var familyPrefixes = CatalogueFamilyPrefixes();
        var names = new List<string>();
        foreach (var family in DeniedFamilies())
        {
            var name = family.GetProperty("name").GetString()!;
            names.Add(name);
            Assert.Contains(name, spans);
            foreach (var prefix in Strings(family.GetProperty("prefixes")))
            {
                Assert.Contains(prefix, spans);
                Assert.True(familyPrefixes.Contains(prefix) || known.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)),
                    $"no rule id in the code or the catalogue starts with {prefix}");
            }
            foreach (var category in Strings(family.GetProperty("categories")))
                Assert.Contains(category, spans);
        }
        // The families the rule must deny, as the issue states them.
        Assert.Superset(new HashSet<string> { "security", "secrets", "licence", "dependency", "architecture", "ai-inventory", "policy" }, names.ToHashSet());
    }

    [Fact]
    public void EveryDeniedPath_AndPeopleOnlyPart_IsOnThePage()
    {
        var paths = Data().GetProperty("paths");
        var spans = CodeSpans();
        var globs = Strings(paths.GetProperty("deniedGlobs"));
        var segments = Strings(paths.GetProperty("deniedSegments"));
        var people = Strings(paths.GetProperty("peopleOnlySegmentContains"));
        Assert.All(globs.Concat(segments).Concat(people), value => Assert.Contains(value, spans));
        Assert.Superset(new HashSet<string> { "node_modules", "vendor", "migrations" }, segments.ToHashSet());
        Assert.Equal(new[] { "auth", "security", "crypto", "secrets" }, people);
    }

    [Fact]
    public void Fixer_IsKeptApartFromTheTester_AndNeverMerges()
    {
        var fixer = Data().GetProperty("fixer");
        var spans = CodeSpans();
        foreach (var key in new[] { "testerIsNotFixer", "isolatedCopy", "buildMustPass", "testsMustPass" })
        {
            Assert.True(fixer.GetProperty(key).GetBoolean(), key);
            Assert.Contains(key, spans);
        }
        Assert.False(fixer.GetProperty("autoMerge").GetBoolean());
        Assert.Contains("autoMerge", spans);
        Assert.Equal(5, fixer.EnumerateObject().Count());
    }

    [Fact]
    public void Page_SaysThereIsNoAutoFixModeToday_AndLinksTheData()
    {
        var page = Page();
        Assert.Contains("EIP has no auto-fix mode today", page);
        Assert.Contains("](../../review-host/policy/auto-fix-eligibility.json)", page);
        Assert.Contains("widened only on evidence", page);
    }
}
