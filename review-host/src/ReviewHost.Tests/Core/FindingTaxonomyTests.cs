using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;
using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Tests.Core;

/// <summary>The fixed category and the fix effort of a finding (FindingTaxonomy): every rule has an entry, the keys, the effort rules and the artefacts.</summary>
public class FindingTaxonomyTests : IDisposable
{
    private readonly string _outputDir = Path.Combine(Path.GetTempPath(), $"eip-taxonomy-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_outputDir, true); } catch { }
    }

    private static Finding F(string rule, string? id = null, FindingFix? fix = null, double? ratio = null, bool secret = false) => new()
    {
        Id = id ?? rule,
        Severity = Severity.Minor,
        Rule = rule,
        Message = "m",
        File = "src/orders/checkout.ts",
        Line = 3,
        Category = "free text",
        Fix = fix,
        OverLimitRatio = ratio,
        IsSecret = secret
    };

    private static readonly FindingFix OneLineFix = new() { StartLine = 3, EndLine = 3, ReplacementText = "const x = 1;" };

    // The forms the scan reads in a production source file:
    // - Rule = <right-hand side>, where the right-hand side is a string literal, a string constant or one of AllowedRuleExpressions for that file;
    //   anything else is unresolved and fails the scan;
    // - the rule argument of PrHygieneSkill.Make, the helper that takes the rule as a parameter, which must be a string literal or a string constant. The call
    //   may name the type with its namespace (ReviewHost.Skills.PrHygieneSkill.Make), and it may leave the type out in PrHygieneSkill.cs and in a file
    //   with "using static ...PrHygieneSkill;", unless that file declares a Make method of its own, which its bare calls then name. A declaration is a
    //   type name before Make (MakeDeclaration); a keyword before it, such as return, or a query keyword, such as select or where, is not a type name. Spaces around the full
    //   stop and before the bracket are allowed. A call inside a comment or a string is not code and is left out. Each file's calls are also counted
    //   (MakeCallCandidate); when the regex read fewer of them, for example because the first argument holds brackets, the scan fails and names the file.
    //   A call through a type alias (an alias is a second name for a type: "using PH = ...PrHygieneSkill;" then PH.Make(...)) is counted and read like
    //   PrHygieneSkill.Make(...) in the file that declares the alias, and in every file when the alias is a "global using" (PrHygieneSkillAlias). A call
    //   with type arguments (Make<T>(...)) is counted and read too. Not seen: type arguments that hold their own brackets (Make<List<int>>(...) or a
    //   tuple), bare Make(...) calls that rely on a "global using static" in another file, and a <Using> item in a project file; write the call as
    //   PrHygieneSkill.Make(...) to be sure it is seen. A member path such as obj.PH.Make(...) is read as an alias call, which errs the safe way;
    // - a constant whose name holds Rule;
    // - a literal finding id of a rule that is looked up by finding id (PrRisk-..., DependencyReview-...); an interpolated one ($"PrRisk-{...}") fails the scan.
    // A string constant is a bare name of the same file or TypeName.Const, where TypeName is the type that declares it. A member of an instance, such as
    // x.Rule, is never resolved as a constant, even when one constant of that name exists.
    private static readonly Regex RuleAssignment = new(@"\bRule\s*=(?!=)\s*(?<rhs>[^,;\r\n}]+?)\s*(?=[,;\r\n}])", RegexOptions.CultureInvariant);
    // The qualifier is any type name with its namespace (type is its last part), so a call through an alias is matched too; IsPrHygieneSkillCall keeps the
    // calls whose type is PrHygieneSkill or one of its aliases. TypeArguments is the optional <...> after Make.
    private const string MakeQualifier = @"(?<!\w)(?<!\.\s*)(?<!\bFinding\s+)(?<qualifier>(?:\w+\s*\.\s*)*(?<type>\w+)\s*\.\s*)?Make";
    private const string TypeArguments = @"(?:\s*<[^<>()]*>)?";
    private static readonly Regex RuleHelperCall = new(MakeQualifier + TypeArguments + @"\s*\(\s*[^,()]+,\s*(?<arg>[^,]+?)\s*,", RegexOptions.CultureInvariant);
    private static readonly Regex MakeCallCandidate = new(MakeQualifier + TypeArguments + @"\s*\(", RegexOptions.CultureInvariant);
    private static readonly Regex MakeDeclaration = new(@"\b(?!(?:return|await|new|throw|else|yield|in|is|as|case|when|and|or|not|from|where|select|group|orderby|let|on|equals|into|join|by|ascending|descending)\b)\w+(?:<[^<>()]*>)?\??(?:\[\])?\s+Make" + TypeArguments + @"\s*\(", RegexOptions.CultureInvariant);
    private static readonly Regex UsingStaticPrHygieneSkill = new(@"\busing\s+static\s+(?:global::)?(?:\w+\.)*PrHygieneSkill\s*;", RegexOptions.CultureInvariant);
    private static readonly Regex PrHygieneSkillAlias = new(@"(?<global>\bglobal\s+)?\busing\s+(?<alias>\w+)\s*=\s*(?:global::)?(?:\w+\s*\.\s*)*PrHygieneSkill\s*;", RegexOptions.CultureInvariant);
    private static readonly Regex RuleConstant = new(@"const\s+string\s+\w*Rule\w*\s*=\s*""(?<id>[^""]+)""", RegexOptions.CultureInvariant);
    private static readonly Regex StringConstant = new(@"const\s+string\s+(?<name>\w+)\s*=\s*(?<rhs>[^;]+?)\s*;", RegexOptions.CultureInvariant);
    private static readonly Regex TypeDeclaration = new(@"\b(?:class|struct|record|interface)\s+(?<type>[A-Z]\w*)", RegexOptions.CultureInvariant);
    private static readonly Regex StringLiteral = new(@"^""(?<id>[^""]*)""$", RegexOptions.CultureInvariant);
    private static readonly Regex BareName = new(@"^(?<name>\w+)$", RegexOptions.CultureInvariant);
    private static readonly Regex TypeQualifiedName = new(@"^(?:\w+\.)*(?<type>[A-Z]\w*)\.(?<name>\w+)$", RegexOptions.CultureInvariant);
    private static readonly Regex FindingIdLiteral = new(@"(?<!\$)""(?<id>(?:PrRisk|DependencyReview)-[A-Za-z]+)""", RegexOptions.CultureInvariant);
    private static readonly Regex FindingIdInterpolated = new(@"\$""(?:PrRisk|DependencyReview)-[^""]*""", RegexOptions.CultureInvariant);

    /// <summary>The file of <see cref="PrHygieneSkill"/>, where the helper <c>Make</c> is called without its type name.</summary>
    private const string PrHygieneSkillFile = "ReviewHost.Plugins/Skills/PrHygieneSkill.cs";

    /// <summary>
    /// Right-hand sides of <c>Rule =</c> that the scan cannot resolve to one id and accepts, each only in its own file (the path under <c>review-host/src</c>),
    /// for a reason: the <c>rule</c> parameter of <c>PrHygieneSkill.Make</c>, whose callers the scan checks instead (<see cref="RuleHelperCall"/>); a rule
    /// named by the policy, a scanner or the AI model (custom rules, policy suppressions, SARIF ingest, AI review); and records other than a finding that copy
    /// a rule (fix artefacts, the dashboard record). An entry that no longer matches any assignment fails the scan, so the list cannot grow stale.
    /// </summary>
    private static readonly HashSet<(string File, string Expression)> AllowedRuleExpressions =
    [
        (PrHygieneSkillFile, "rule"),
        ("ReviewHost.Plugins/Skills/CustomRulesSkill.cs", "rule.RuleName"),
        ("ReviewHost.Core/PolicyLoader.cs", "rule"),
        ("ReviewHost.Core/SarifIngest.cs", "rule"),
        ("ReviewHost.Core/DashboardRecordWriter.cs", "Clean(f.Rule) ?? \"\""),
        ("ReviewHost.Plugins.AI/AICodeReviewPlugin.cs", "rule"),
        ("ReviewHost.Plugins.AI/AICodeReviewPlugin.cs", "string.Equals(rule"),
        ("ReviewHost.Plugins.AI/AiFindingValidator.cs", "IsValidRule(finding.Rule) ? finding.Rule : DefaultRule"),
        ("ReviewHost.Plugins.AI/AiReplyParser.cs", "ReadString(item"),
        ("ReviewHost.Plugins.AI/Autofix/FixArtefacts.cs", "Text(item"),
        ("ReviewHost.Plugins.AI/Autofix/FixArtefacts.cs", "Clean(f.Rule)"),
        ("ReviewHost.Plugins.AI/Autofix/FixRun.cs", "finding.Rule"),
    ];

    /// <summary>
    /// What the scan found: the ids, the places it could not resolve, the allow-list entries it used, and the files with <c>PrHygieneSkill.Make</c> calls
    /// that the call regex could not read.
    /// </summary>
    internal sealed record ScanResult(SortedSet<string> Ids, List<string> Unresolved, HashSet<(string File, string Expression)> Allowed, List<string> UnreadCalls)
    {
        public ScanResult() : this(new SortedSet<string>(StringComparer.Ordinal), [], [], []) { }
    }

    /// <summary>One <c>const string</c> declaration: its file, the type that declares it, its name and its right-hand side.</summary>
    internal sealed record ConstantDeclaration(string File, string Type, string Name, string Rhs);

    /// <summary>The values of the string constants of the source, by file and bare name, and by type and name.</summary>
    internal sealed class ConstantTable
    {
        private readonly Dictionary<string, HashSet<string>> _byFile = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _byType = new(StringComparer.Ordinal);

        /// <summary>Reads the declarations, resolving a constant that names another constant, up to a chain of five.</summary>
        public ConstantTable(IReadOnlyList<ConstantDeclaration> declarations)
        {
            for (var pass = 0; pass < 5; pass++)
                foreach (var d in declarations)
                    if (Resolve(d.File, d.Rhs) is { } value)
                    {
                        Add(_byFile, $"{d.File}|{d.Name}", value);
                        Add(_byType, $"{d.Type}.{d.Name}", value);
                    }
        }

        private static void Add(Dictionary<string, HashSet<string>> map, string key, string value)
        {
            if (!map.TryGetValue(key, out var values))
                map[key] = values = new HashSet<string>(StringComparer.Ordinal);
            values.Add(value);
        }

        /// <summary>
        /// The id an expression of <paramref name="file"/> names, or null: a string literal, a bare constant of the same file, or <c>TypeName.Const</c> of the
        /// type that declares it. A bare name that is not a constant of the file may be a property or a local, and <c>x.Rule</c> is a member of an instance.
        /// </summary>
        public string? Resolve(string file, string expression)
        {
            if (StringLiteral.Match(expression) is { Success: true } literal)
                return literal.Groups["id"].Value;
            if (BareName.Match(expression) is { Success: true } bare)
                return Single(_byFile, $"{file}|{bare.Groups["name"].Value}");
            if (TypeQualifiedName.Match(expression) is { Success: true } qualified)
                return Single(_byType, $"{qualified.Groups["type"].Value}.{qualified.Groups["name"].Value}");
            return null;
        }

        private static string? Single(Dictionary<string, HashSet<string>> map, string key) =>
            map.TryGetValue(key, out var values) && values.Count == 1 ? values.First() : null;
    }

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "review-host", "src")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "review-host", "src");
    }

    /// <summary>The production source files, each with its path under <c>review-host/src</c> (with <c>/</c>) and its text.</summary>
    private static List<(string File, string Text)> ProductionSources()
    {
        var root = SourceRoot();
        var sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}ReviewHost.Tests{sep}", StringComparison.Ordinal) && !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal)
                && !f.EndsWith($"{sep}FindingTaxonomy.cs", StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => (Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText(f)))
            .ToList();
    }

    /// <summary>
    /// The <c>const string</c> declarations of one file, each with the type declared last before it. The scan does not read braces, so a constant declared
    /// after a nested type is filed under the nested type: <c>Outer.Const</c> then does not resolve and is reported as unresolved. That is the safe way round,
    /// because the scan fails rather than reading a wrong id; declare the constant before the nested type, or name it from its own file without the type.
    /// </summary>
    internal static IEnumerable<ConstantDeclaration> ConstantsOf(string file, string text)
    {
        var types = TypeDeclaration.Matches(text);
        foreach (Match m in StringConstant.Matches(text))
        {
            var type = types.LastOrDefault(t => t.Index < m.Index)?.Groups["type"].Value ?? "";
            yield return new ConstantDeclaration(file, type, m.Groups["name"].Value, m.Groups["rhs"].Value);
        }
    }

    /// <summary>
    /// Every rule id and every finding id of a rule looked up by finding id that the production code writes, read from the source, the places the scan
    /// could not resolve and the allow-list entries it used. A new rule without an entry, or a rule the scan cannot read, fails
    /// <see cref="EveryRuleInTheSource_HasATableEntry"/>.
    /// </summary>
    internal static ScanResult RuleIdsInSource()
    {
        var sources = ProductionSources();
        var constants = new ConstantTable(sources.SelectMany(s => ConstantsOf(s.File, s.Text)).ToList());
        var globalAliases = sources.SelectMany(s => AliasesOf(s.Text).Where(a => a.Global).Select(a => a.Name)).ToHashSet(StringComparer.Ordinal);
        var result = new ScanResult();
        foreach (var (file, text) in sources)
            ScanFile(file, text, constants, result, globalAliases);
        return result;
    }

    /// <summary>The <c>using X = ...PrHygieneSkill;</c> aliases of one file, in code only, each with whether it is a <c>global using</c>.</summary>
    internal static IEnumerable<(string Name, bool Global)> AliasesOf(string text) =>
        InCode(PrHygieneSkillAlias, text, CSharpCodeMask.Of(text)).Select(m => (m.Groups["alias"].Value, m.Groups["global"].Success)).ToList();

    /// <summary>
    /// Adds what one source file writes to <paramref name="result"/>: its ids, the places it cannot resolve and the allow-list entries it uses.
    /// <paramref name="globalAliases"/> are the <c>global using</c> aliases of <c>PrHygieneSkill</c> from every file, which name it in this file too.
    /// </summary>
    internal static void ScanFile(string file, string text, ConstantTable constants, ScanResult result, IReadOnlySet<string>? globalAliases = null)
    {
        foreach (Match m in RuleAssignment.Matches(text))
            Check(file, m.Groups["rhs"].Value, "Rule = ", allowList: true, constants, result);
        var code = CSharpCodeMask.Of(text);
        var bareCalls = file == PrHygieneSkillFile || (UsingStaticPrHygieneSkill.IsMatch(text) && !InCode(MakeDeclaration, text, code).Any());
        var typeNames = new HashSet<string>(globalAliases ?? new HashSet<string>(), StringComparer.Ordinal) { "PrHygieneSkill" };
        typeNames.UnionWith(AliasesOf(text).Select(a => a.Name));
        var calls = InCode(RuleHelperCall, text, code).Where(m => IsPrHygieneSkillCall(m, bareCalls, typeNames)).ToList();
        foreach (var m in calls)
            Check(file, m.Groups["arg"].Value, "PrHygieneSkill.Make(id, ", allowList: false, constants, result);
        var found = InCode(MakeCallCandidate, text, code).Count(m => IsPrHygieneSkillCall(m, bareCalls, typeNames));
        CountMakeCalls(file, found, calls.Count, result);
        foreach (Match m in RuleConstant.Matches(text).Concat(FindingIdLiteral.Matches(text)))
            result.Ids.Add(m.Groups["id"].Value);
        result.Unresolved.AddRange(FindingIdInterpolated.Matches(text).Select(m => $"{file}: {m.Value}"));
    }

    /// <summary>
    /// Records <paramref name="file"/> in <see cref="ScanResult.UnreadCalls"/> when it holds more <c>PrHygieneSkill.Make(</c> calls (the declaration left out)
    /// than the call regex read, such as a call whose first argument holds brackets, so a call the regex misses cannot hide a rule.
    /// </summary>
    private static void CountMakeCalls(string file, int found, int read, ScanResult result)
    {
        if (found > read)
            result.UnreadCalls.Add($"{file}: the scan found {found} PrHygieneSkill.Make call(s) but could read only {read}");
    }

    /// <summary>
    /// Whether a match of <see cref="RuleHelperCall"/> or <see cref="MakeCallCandidate"/> calls <c>PrHygieneSkill.Make</c>: a call whose type is
    /// <c>PrHygieneSkill</c> or one of its aliases (<paramref name="typeNames"/>), or a call with no type name in a file where that names the helper.
    /// </summary>
    private static bool IsPrHygieneSkillCall(Match m, bool bareCalls, IReadOnlySet<string> typeNames) =>
        m.Groups["qualifier"].Success ? typeNames.Contains(m.Groups["type"].Value) : bareCalls;

    /// <summary>The matches of <paramref name="pattern"/> that start in code, not inside a comment or a string (<see cref="CSharpCodeMask"/>).</summary>
    private static IEnumerable<Match> InCode(Regex pattern, string text, bool[] code) => pattern.Matches(text).Where(m => code[m.Index]);

    /// <summary>
    /// The failure message for files whose <c>PrHygieneSkill.Make</c> calls the scan counted but could not read all of, with the likely causes in plain words.
    /// </summary>
    internal static string UnreadCallsMessage(IEnumerable<string> unreadCalls) =>
        "files with PrHygieneSkill.Make calls that the scan cannot read. The likely causes: brackets in the first argument (put it in a local or a constant "
            + "first); a comment or a string inside the call that holds a comma or a bracket; or an unusual form, such as a cast or a lambda as the first "
            + "argument, or fewer than three arguments. Write the call as Make(id, rule, ...) with a plain first argument: " + string.Join("; ", unreadCalls);

    /// <summary>Adds the id one expression names, or the allow-list entry it matches, or else records it as unresolved.</summary>
    private static void Check(string file, string expression, string form, bool allowList, ConstantTable constants, ScanResult result)
    {
        if (constants.Resolve(file, expression) is { } id)
            result.Ids.Add(id);
        else if (allowList && AllowedRuleExpressions.Contains((file, expression)))
            result.Allowed.Add((file, expression));
        else
            result.Unresolved.Add($"{file}: {form}{expression}");
    }

    /// <summary>Scans one made-up source file, with the given constant declarations of the other files.</summary>
    private static ScanResult ScanOne(string file, string text, params ConstantDeclaration[] others)
    {
        var constants = new ConstantTable(ConstantsOf(file, text).Concat(others).ToList());
        var result = new ScanResult();
        ScanFile(file, text, constants, result);
        return result;
    }

    [Fact]
    public void EveryRuleInTheSource_HasATableEntry()
    {
        var (ids, unresolved, allowed, unreadCalls) = RuleIdsInSource();
        Assert.True(ids.Count >= 45, $"the source scan found only {ids.Count} ids: {string.Join(", ", ids)}");
        Assert.True(unresolved.Count == 0, "rule ids the scan cannot resolve (use a string constant, or add the file and the expression to AllowedRuleExpressions with its reason; "
            + "a constant declared after a nested type is read as a member of the nested type, so declare it first): " + string.Join("; ", unresolved));
        Assert.True(unreadCalls.Count == 0, UnreadCallsMessage(unreadCalls));
        var unused = AllowedRuleExpressions.Except(allowed).Select(e => $"{e.File}: {e.Expression}").ToList();
        Assert.True(unused.Count == 0, "AllowedRuleExpressions entries that no Rule = assignment uses any more: " + string.Join("; ", unused));

        // The rules looked up by finding id hold their ids in the table instead. AI-General is the default AI rule, which names no category.
        var missing = ids.Where(id => !FindingTaxonomy.FindingIdRules.Contains(id) && id != AiFindingValidator.DefaultRule && !FindingTaxonomy.Table.ContainsKey(id)).ToList();
        Assert.True(missing.Count == 0, "rules without a FindingTaxonomy.Table entry: " + string.Join(", ", missing));
    }

    [Fact]
    public void AnAllowListEntry_AppliesOnlyInItsOwnFile()
    {
        const string Text = "var f = new Finding { Rule = rule, Message = \"m\" };";

        Assert.Empty(ScanOne(PrHygieneSkillFile, Text).Unresolved);
        Assert.Equal(["ReviewHost.Plugins/Skills/NewSkill.cs: Rule = rule"], ScanOne("ReviewHost.Plugins/Skills/NewSkill.cs", Text).Unresolved.ToArray());
    }

    [Theory]
    [InlineData("PrHygieneSkill.Make(id, \"NewRule\", rule.Severity, rule.Mode, m, s)", "NewRule", null)]
    [InlineData("PrHygieneSkill.Make(id, PrHygieneSkill.TitleRule, rule.Severity, rule.Mode, m, s)", "PrHygiene-Title", null)]
    [InlineData("PrHygieneSkill.Make(id, name, rule.Severity, rule.Mode, m, s)", null, "ReviewHost.Plugins/Skills/NewCheck.cs: PrHygieneSkill.Make(id, name")]
    [InlineData("ReviewHost.Skills.PrHygieneSkill.Make(id, \"NewRule\", rule.Severity, rule.Mode, m, s)", "NewRule", null)]
    [InlineData("Other.Make(id, path, m, s)", null, null)]
    [InlineData("Make(id, path, m, s)", null, null)]
    public void TheRuleArgument_OfPrHygieneSkillMake_IsChecked(string call, string? id, string? unresolved)
    {
        var title = new ConstantDeclaration(PrHygieneSkillFile, "PrHygieneSkill", "TitleRule", "\"PrHygiene-Title\"");

        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", $"findings.Add({call});", title);

        string[] ids = id is null ? [] : [id];
        string[] places = unresolved is null ? [] : [unresolved];
        Assert.Equal(ids, result.Ids.ToArray());
        Assert.Equal(places, result.Unresolved.ToArray());
    }

    [Fact]
    public void TheMakeHelper_InItsOwnFile_IsCheckedWithoutItsTypeName_AndItsDeclarationIsNot()
    {
        const string Text = """
            public sealed class PrHygieneSkill
            {
                public const string TitleRule = "PrHygiene-Title";
                void Run() { findings.Add(Make("PrHygiene-TitleTooShort", TitleRule, s, m, "a", "b")); findings.Add(Make("x", "NewRule", s, m, "a", "b")); }
                internal static Finding Make(string id, string rule, Severity severity, PrCheckMode mode, string message, string suggestion) => new() { Rule = rule };
            }
            """;

        var result = ScanOne(PrHygieneSkillFile, Text);

        Assert.Equal(["NewRule", "PrHygiene-Title"], result.Ids.ToArray());
        Assert.Empty(result.Unresolved);
    }

    [Theory]
    [InlineData("PrHygieneSkill.Make(Id(x), \"PrHygiene-Bogus\", s, m, a, b)")]
    [InlineData("ReviewHost.Skills.PrHygieneSkill.Make(Ids.Of(x), \"PrHygiene-Bogus\", s, m, a, b)")]
    public void AMakeCallTheRegexCannotRead_FailsTheScan_AndNamesTheFile(string call)
    {
        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", $"findings.Add(PrHygieneSkill.Make(id, PrHygieneSkill.TitleRule, s, m, a, b));\nfindings.Add({call});");

        Assert.Equal(["ReviewHost.Plugins/Skills/NewCheck.cs: the scan found 2 PrHygieneSkill.Make call(s) but could read only 1"], result.UnreadCalls.ToArray());
    }

    [Fact]
    public void AMakeCallThroughUsingStatic_IsChecked()
    {
        const string Text = "using static ReviewHost.Skills.PrHygieneSkill;\nclass NewCheck { void Run() { findings.Add(Make(id, \"NewRule\", s, m, a, b)); findings.Add(Make(Id(x), \"Bogus\", s, m, a, b)); } }";

        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", Text);

        Assert.Equal(["NewRule"], result.Ids.ToArray());
        Assert.Equal(["ReviewHost.Plugins/Skills/NewCheck.cs: the scan found 2 PrHygieneSkill.Make call(s) but could read only 1"], result.UnreadCalls.ToArray());
    }

    [Theory]
    // An alias is a second name for the type, so a call through it is counted and read like PrHygieneSkill.Make, also with global:: or a spaced full stop.
    [InlineData("using PH = ReviewHost.Skills.PrHygieneSkill;", "PH.Make(id, \"NewRule\", s, m, a, b)")]
    [InlineData("using PH = global::ReviewHost.Skills.PrHygieneSkill;", "PH . Make(id, \"NewRule\", s, m, a, b)")]
    [InlineData("global using Hygiene = ReviewHost.Skills.PrHygieneSkill;", "Hygiene.Make(id, \"NewRule\", s, m, a, b)")]
    // Type arguments after Make do not hide the call.
    [InlineData("", "PrHygieneSkill.Make<Finding>(id, \"NewRule\", s, m, a, b)")]
    [InlineData("using PH = ReviewHost.Skills.PrHygieneSkill;", "PH.Make<Finding> (id, \"NewRule\", s, m, a, b)")]
    [InlineData("using static ReviewHost.Skills.PrHygieneSkill;", "Make<Finding>(id, \"NewRule\", s, m, a, b)")]
    public void AMakeCallThroughAnAlias_OrWithTypeArguments_IsCountedAndRead(string usingLine, string call)
    {
        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", $"{usingLine}\nclass NewCheck {{ void Run() {{ findings.Add({call}); }} }}");

        Assert.Equal(["NewRule"], result.Ids.ToArray());
        Assert.Empty(result.Unresolved);
        Assert.Empty(result.UnreadCalls);
    }

    [Theory]
    [InlineData("PH.Make(Id(x), \"PrHygiene-Bogus\", s, m, a, b)")]
    [InlineData("PH.Make<Finding>(Id(x), \"PrHygiene-Bogus\", s, m, a, b)")]
    public void AnAliasCallTheRegexCannotRead_FailsTheScan(string call)
    {
        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", $"using PH = ReviewHost.Skills.PrHygieneSkill;\nfindings.Add({call});");

        Assert.Equal(["ReviewHost.Plugins/Skills/NewCheck.cs: the scan found 1 PrHygieneSkill.Make call(s) but could read only 0"], result.UnreadCalls.ToArray());
    }

    [Fact]
    public void AnAliasOfAnotherType_OrInAComment_IsNotPrHygieneSkill()
    {
        const string Text = "using PH = ReviewHost.Skills.OtherSkill;\n// using Q = ReviewHost.Skills.PrHygieneSkill;\nclass NewCheck { void Run() { PH.Make(Id(x), 2); Q.Make(Id(x), 2); } }";

        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", Text);

        Assert.Empty(result.Ids);
        Assert.Empty(result.Unresolved);
        Assert.Empty(result.UnreadCalls);
    }

    [Fact]
    public void AGlobalUsingAlias_InOneFile_NamesTheHelperInAnother()
    {
        var aliases = AliasesOf("global using PH = ReviewHost.Skills.PrHygieneSkill;\nusing Local = ReviewHost.Skills.PrHygieneSkill;").ToList();
        var result = new ScanResult();

        ScanFile("ReviewHost.Plugins/Skills/NewCheck.cs", "findings.Add(PH.Make(id, \"NewRule\", s, m, a, b));", new ConstantTable([]), result,
            aliases.Where(a => a.Global).Select(a => a.Name).ToHashSet(StringComparer.Ordinal));

        Assert.Equal([("PH", true), ("Local", false)], aliases);
        Assert.Equal(["NewRule"], result.Ids.ToArray());
    }

    [Theory]
    // A call in a comment or a string is not code: neither the count nor the reading sees it.
    [InlineData("// PrHygieneSkill.Make(Id(x), \"PrHygiene-Bogus\", s, m, a, b)\n")]
    [InlineData("/* PrHygieneSkill.Make(Id(x),\n \"PrHygiene-Bogus\", s, m, a, b) */")]
    [InlineData("var t = \"PrHygieneSkill.Make(Id(x), \\\"PrHygiene-Bogus\\\", s, m, a, b)\";")]
    [InlineData("var t = @\"PrHygieneSkill.Make(Id(x), \"\"PrHygiene-Bogus\"\", s, m, a, b)\";")]
    [InlineData("var t = \"\"\"\n    PrHygieneSkill.Make(Id(x), \"PrHygiene-Bogus\", s, m, a, b)\n    \"\"\";")]
    [InlineData("var q = '\"'; var t = \"PrHygieneSkill.Make(Id(x), s)\";")]
    public void AMakeCallInACommentOrAString_IsNotCountedOrRead(string line)
    {
        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", $"{line}\nfindings.Add(PrHygieneSkill.Make(id, \"NewRule\", s, m, a, b));");

        Assert.Equal(["NewRule"], result.Ids.ToArray());
        Assert.Empty(result.Unresolved);
        Assert.Empty(result.UnreadCalls);
    }

    [Fact]
    public void AVerbatimStringOfOneQuoteMark_IsNotTakenForARawString()
    {
        // @"""" is a verbatim string that holds one quote mark. A raw string cannot have @ in front, so the call after it is still code.
        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", "var t = @\"\"\"\"; findings.Add(PrHygieneSkill.Make(id, \"PrHygiene-Bogus\", s, m, a, b));");

        Assert.Equal(["PrHygiene-Bogus"], result.Ids.ToArray());
        Assert.False(FindingTaxonomy.Table.ContainsKey("PrHygiene-Bogus"));
        Assert.Empty(result.UnreadCalls);
    }

    [Theory]
    // The count and the reading take the same spaces around the full stop and before the bracket.
    [InlineData("PrHygieneSkill . Make (id, \"NewRule\", s, m, a, b)")]
    [InlineData("ReviewHost.Skills . PrHygieneSkill.Make\n(id, \"NewRule\", s, m, a, b)")]
    public void AMakeCallWithSpaces_IsCountedAndRead(string call)
    {
        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", $"findings.Add({call});");

        Assert.Equal(["NewRule"], result.Ids.ToArray());
        Assert.Empty(result.UnreadCalls);
    }

    [Fact]
    public void AMemberCallNamedMake_WithSpacesBeforeItsFullStop_IsNotABareCall()
    {
        const string Text = "using static ReviewHost.Skills.PrHygieneSkill;\nclass NewCheck { void Run() { other . Make(Id(x), 2); } }";

        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", Text);

        Assert.Empty(result.Unresolved);
        Assert.Empty(result.UnreadCalls);
    }

    [Fact]
    public void InAUsingStaticFile_ThatDeclaresItsOwnMake_BareCallsAreLeftOut_AndQualifiedCallsAreRead()
    {
        const string Text = """
            using static ReviewHost.Skills.PrHygieneSkill;
            class NewCheck
            {
                private static int Make(int a, int b) => a + b;
                void Run() { var n = Make(Id(x), 2); findings.Add(PrHygieneSkill.Make(id, "NewRule", s, m, a, b)); }
            }
            """;

        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", Text);

        Assert.Equal(["NewRule"], result.Ids.ToArray());
        Assert.Empty(result.Unresolved);
        Assert.Empty(result.UnreadCalls);
    }

    [Theory]
    // A query keyword in front of Make (select, where, orderby, group, by, on, equals) is not a return type, so the call is not taken for a declaration.
    [InlineData("var r = from x in xs select Make(id, \"PrHygiene-Bogus\", s, m, a, b);")]
    [InlineData("var r = from x in xs where Make(id, \"PrHygiene-Bogus\", s, m, a, b) != null select x;")]
    [InlineData("var r = from x in xs orderby Make(id, \"PrHygiene-Bogus\", s, m, a, b).Rule select x;")]
    [InlineData("var r = from x in xs group Make(id, \"PrHygiene-Bogus\", s, m, a, b) by x;")]
    [InlineData("var r = from x in xs group x by Make(id, \"PrHygiene-Bogus\", s, m, a, b);")]
    [InlineData("var r = from x in xs join y in ys on Make(id, \"PrHygiene-Bogus\", s, m, a, b) equals y select x;")]
    [InlineData("var r = from x in xs join y in ys on y equals Make(id, \"PrHygiene-Bogus\", s, m, a, b) select x;")]
    public void InAUsingStaticFile_ABareCallAfterAQueryKeyword_IsRead(string query)
    {
        var result = ScanOne("ReviewHost.Plugins/Skills/NewCheck.cs", $"using static ReviewHost.Skills.PrHygieneSkill;\nclass NewCheck {{ void Run() {{ {query} }} }}");

        Assert.Equal(["PrHygiene-Bogus"], result.Ids.ToArray());
        Assert.Empty(result.UnreadCalls);
    }

    [Fact]
    public void TheUnreadCallsMessage_NamesEachLikelyCause()
    {
        var message = UnreadCallsMessage(["ReviewHost.Plugins/Skills/NewCheck.cs: the scan found 2 PrHygieneSkill.Make call(s) but could read only 1"]);

        Assert.Contains("brackets in the first argument", message, StringComparison.Ordinal);
        Assert.Contains("a comment or a string inside the call", message, StringComparison.Ordinal);
        Assert.Contains("an unusual form", message, StringComparison.Ordinal);
        Assert.EndsWith("ReviewHost.Plugins/Skills/NewCheck.cs: the scan found 2 PrHygieneSkill.Make call(s) but could read only 1", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AConstantAfterANestedType_IsFiledUnderTheNestedType_AndReportedAsUnresolved()
    {
        // The scan does not read braces, so XRule below is filed as Inner.XRule. Outer.XRule from another file then does not resolve: the scan fails with
        // this entry instead of reading a wrong id. Declaring the constant before the nested type fixes it.
        const string Outer = """
            public static class Outer
            {
                private sealed class Inner { }
                public const string XRule = "Outer-X";
            }
            """;
        var declarations = ConstantsOf("ReviewHost.Core/Outer.cs", Outer).ToArray();

        var result = ScanOne("ReviewHost.Core/New.cs", "var f = new Finding { Rule = Outer.XRule };", declarations);

        Assert.Equal("Inner", Assert.Single(declarations).Type);
        Assert.Empty(result.Ids);
        Assert.Equal(["ReviewHost.Core/New.cs: Rule = Outer.XRule"], result.Unresolved.ToArray());
    }

    [Fact]
    public void AMemberOfAnInstance_IsNeverResolvedAsAConstant()
    {
        // TemplateDrift.Rule is the only constant named Rule here, so an earlier scan read x.Rule as "Templates".
        var drift = new ConstantDeclaration("ReviewHost.Core/Templates/TemplateDrift.cs", "TemplateDrift", "Rule", "\"Templates\"");

        var result = ScanOne("ReviewHost.Core/New.cs", "var a = new Finding { Rule = x.Rule };\nvar b = new Finding { Rule = TemplateDrift.Rule };", drift);

        Assert.Equal(["Templates"], result.Ids.ToArray());
        Assert.Equal(["ReviewHost.Core/New.cs: Rule = x.Rule"], result.Unresolved.ToArray());
    }

    [Fact]
    public void AConstantThatNamesAnotherConstant_IsResolvedThroughIt()
    {
        var scope = new ConstantDeclaration("ReviewHost.Core/PrHygieneScopeIds.cs", "PrHygieneScopeIds", "Rule", "\"PrHygiene-Scope\"");
        var alias = new ConstantDeclaration(PrHygieneSkillFile, "PrHygieneSkill", "ScopeRule", "PrHygieneScopeIds.Rule");

        var result = ScanOne("ReviewHost.Plugins/Skills/PrScopeCheck.cs", "findings.Add(PrHygieneSkill.Make(id, PrHygieneSkill.ScopeRule, s, m, a, b));", scope, alias);

        Assert.Equal(["PrHygiene-Scope"], result.Ids.ToArray());
    }

    [Fact]
    public void TheRuleConstants_HaveATableEntry()
    {
        string[] constants =
        [
            PrHygieneSkill.TitleRule, PrHygieneSkill.DescriptionRule, PrHygieneSkill.WorkItemRule, PrHygieneSkill.LinkedIssueRule,
            PrHygieneSkill.ScopeRule, PrHygieneSkill.DocstringsRule, ChangedLineCoverageSkill.RuleName, DependencyReviewSkill.ChangesId, DependencyReviewSkill.DeniedPackageId,
            DependencyReviewSkill.DeniedLicenceId, DependencyReviewSkill.LicenceNotAllowedId, DependencyReviewSkill.UnknownLicenceId,
            AiInventorySkill.RuleName, PortabilitySkill.RuleName, ActionPinningSkill.RuleName, GateLogic.ConfigurationRule, PluginRunner.PluginFailureRule,
            OrgPolicyLayer.LockViolationRule, TemplateDrift.Rule, SuppressionEngine.SecretScanRule, AstFindingBuilder.FunctionFindingId,
        ];
        foreach (var id in constants)
            Assert.True(FindingTaxonomy.Table.ContainsKey(id), id);
    }

    [Fact]
    public void EveryEntry_UsesAFixedCategoryAndAFixedEffort()
    {
        foreach (var (key, entry) in FindingTaxonomy.Table)
        {
            Assert.True(FindingCategories.All.Contains(entry.Category), $"{key}: {entry.Category}");
            Assert.True(FixEfforts.All.Contains(entry.FixEffort), $"{key}: {entry.FixEffort}");
        }
        Assert.Equal(9, FindingCategories.All.Count);
        Assert.Equal(3, FixEfforts.All.Count);
    }

    [Theory]
    [InlineData("SecretScan", null, FindingCategories.Security, FixEfforts.Moderate)]
    [InlineData("ActionPinning", null, FindingCategories.Security, FixEfforts.QuickWin)]
    [InlineData("Portability", null, FindingCategories.FunctionalCorrectness, FixEfforts.QuickWin)]
    [InlineData("TestExpectation", null, FindingCategories.Tests, FixEfforts.Moderate)]
    [InlineData("PrHygiene-Title", null, FindingCategories.Governance, FixEfforts.QuickWin)]
    [InlineData("PrHygiene-Docstrings", null, FindingCategories.Documentation, FixEfforts.Moderate)]
    [InlineData("EIP-Config", null, FindingCategories.Configuration, FixEfforts.QuickWin)]
    [InlineData("PrRisk", "PrRisk-BlastRadius", FindingCategories.FunctionalCorrectness, FixEfforts.Moderate)]
    [InlineData("PrRisk", "PrRisk-TestImpactGap", FindingCategories.Tests, FixEfforts.Moderate)]
    [InlineData("PrRisk", "PrRisk-ChangedFilesOver", FindingCategories.Maintainability, FixEfforts.LargerChange)]
    [InlineData("PrRisk", "PrRisk-SomethingNew", FindingCategories.NotChecked, FixEfforts.Moderate)]
    [InlineData("Custom-no-console-log", null, FindingCategories.Governance, FixEfforts.QuickWin)]
    [InlineData("DependencyReview", "DependencyReview-Changes", FindingCategories.Security, FixEfforts.Moderate)]
    [InlineData("DependencyReview", "DependencyReview-DeniedPackage", FindingCategories.Security, FixEfforts.Moderate)]
    [InlineData("DependencyReview", "DependencyReview-DeniedLicence", FindingCategories.Governance, FixEfforts.Moderate)]
    [InlineData("DependencyReview", "DependencyReview-LicenceNotAllowed", FindingCategories.Governance, FixEfforts.Moderate)]
    [InlineData("DependencyReview", "DependencyReview-UnknownLicence", FindingCategories.Governance, FixEfforts.QuickWin)]
    [InlineData("WorkItemContext", "WorkItemContext-Truncated", FindingCategories.Configuration, FixEfforts.QuickWin)]
    [InlineData("AI-Security", "AICodeReview-0", FindingCategories.Security, FixEfforts.Moderate)]
    [InlineData("AI-BugRisk", "AICodeReview-1", FindingCategories.FunctionalCorrectness, FixEfforts.Moderate)]
    [InlineData("AI-Performance", "AICodeReview-2", FindingCategories.Performance, FixEfforts.Moderate)]
    [InlineData("AI-General", "AICodeReview-3", FindingCategories.NotChecked, FixEfforts.Moderate)]
    [InlineData("SecretScan", "AICodeReview-4", FindingCategories.NotChecked, FixEfforts.Moderate)]
    [InlineData("gitleaks.generic-api-key", "SarifIngest-gitleaks.generic-api-key", FindingCategories.NotChecked, FixEfforts.Moderate)]
    [InlineData("semgrep.ingest-incomplete", "SarifIngest-semgrep.ingest-incomplete", FindingCategories.NotChecked, FixEfforts.Moderate)]
    [InlineData("Acme-Unknown", null, FindingCategories.NotChecked, FixEfforts.Moderate)]
    public void Classify_UsesTheKeyOfTheFinding(string rule, string? id, string category, string effort)
    {
        Assert.Equal(new FindingClass(category, effort), FindingTaxonomy.Classify(F(rule, id)));
    }

    [Fact]
    public void TheIncompleteReadFinding_IsConfiguration_OnlyWhenItAlwaysGates()
    {
        var finding = F("semgrep.ingest-incomplete", "SarifIngest-semgrep.ingest-incomplete") with { AlwaysGates = true };

        Assert.Equal(FindingCategories.Configuration, FindingTaxonomy.Classify(finding).Category);
        // A scanner rule that is only named ingest-incomplete is an ordinary ingested result.
        Assert.Equal(FindingCategories.NotChecked, FindingTaxonomy.Classify(finding with { AlwaysGates = false }).Category);
    }

    [Fact]
    public void AnIngestedSecret_IsSecurity()
    {
        var c = FindingTaxonomy.Classify(F("gitleaks.generic-api-key", "SarifIngest-gitleaks.generic-api-key", secret: true));

        Assert.Equal(FindingCategories.Security, c.Category);
    }

    [Fact]
    public void AFindingWithADeterministicPatch_IsAQuickWin()
    {
        Assert.Equal(FixEfforts.Moderate, FindingTaxonomy.Classify(F("SecretScan")).FixEffort);
        Assert.Equal(FixEfforts.QuickWin, FindingTaxonomy.Classify(F("SecretScan", fix: OneLineFix)).FixEffort);
        Assert.Equal(FixEfforts.QuickWin, FindingTaxonomy.Classify(F("PrRisk", "PrRisk-ChangedFilesOver", fix: OneLineFix)).FixEffort);
    }

    [Theory]
    [InlineData(null, FixEfforts.Moderate)]
    [InlineData(1.07, FixEfforts.Moderate)]
    [InlineData(1.5, FixEfforts.Moderate)]
    [InlineData(1.51, FixEfforts.LargerChange)]
    [InlineData(3.0, FixEfforts.LargerChange)]
    public void AFunctionOverItsLimits_IsModerateUpToTheRatio_ThenALargerChange(double? ratio, string effort)
    {
        var c = FindingTaxonomy.Classify(F("PrRisk", FindingTaxonomy.FunctionComplexityId, ratio: ratio));

        Assert.Equal(FindingCategories.Maintainability, c.Category);
        Assert.Equal(effort, c.FixEffort);
    }

    [Fact]
    public void AFunctionFindingWithAPatch_IsAQuickWin_BeforeTheRatioRule()
    {
        var c = FindingTaxonomy.Classify(F("PrRisk", FindingTaxonomy.FunctionComplexityId, fix: OneLineFix, ratio: 3.0));

        Assert.Equal(FixEfforts.QuickWin, c.FixEffort);
    }

    [Theory]
    [InlineData(22, FixEfforts.Moderate)]
    [InlineData(23, FixEfforts.LargerChange)]
    public void TheFunctionFinding_CarriesItsRatio_FromTheWorstMetric(int cyclomatic, string effort)
    {
        // Cognitive 16 is 1.07 times its limit of 15; the cyclomatic value decides.
        var metrics = new[] { new FunctionMetrics { File = "src/orders/rules.ts", FunctionName = "classify", StartLine = 1, EndLine = 40, CyclomaticComplexity = cyclomatic, CognitiveComplexity = 16 } };

        var finding = Assert.Single(AstFindingBuilder.BuildFunctionFindings(metrics, new PrRiskConfig(), _ => true));

        Assert.Equal((double)cyclomatic / 15, finding.OverLimitRatio!.Value, 6);
        Assert.Equal(effort, FindingTaxonomy.Classify(finding).FixEffort);
    }

    [Fact]
    public void FindingsJson_WritesTheFixedCategoryAndTheEffort_NextToTheFreeTextCategory()
    {
        ArtifactWriter.Write(_outputDir, [F("Custom-no-var", fix: OneLineFix), F("PrRisk", "PrRisk-BlastRadius")]);

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDir, "findings.json")));
        var findings = doc.RootElement.GetProperty("findings");
        Assert.Equal("free text", findings[0].GetProperty("Category").GetString());
        Assert.Equal(FindingCategories.Governance, findings[0].GetProperty("standardCategory").GetString());
        Assert.Equal(FixEfforts.QuickWin, findings[0].GetProperty("fixEffort").GetString());
        Assert.Equal(FindingCategories.FunctionalCorrectness, findings[1].GetProperty("standardCategory").GetString());
        Assert.Equal(FixEfforts.Moderate, findings[1].GetProperty("fixEffort").GetString());
        Assert.False(findings[0].TryGetProperty("OverLimitRatio", out _));
        Assert.False(findings[0].TryGetProperty("overLimitRatio", out _));
    }

    [Fact]
    public void ReportMd_ShowsTheCategoryLine_RightAfterTheMessage()
    {
        ArtifactWriter.Write(_outputDir, [F("SecretScan") with { Message = "Possible key." }]);

        var lines = File.ReadAllLines(Path.Combine(_outputDir, "report.md")).ToList();
        var message = lines.IndexOf("  Possible key.");
        Assert.True(message > 0, string.Join("\n", lines));
        Assert.Equal("  Category: Security · Fix effort: Moderate", lines[message + 1]);
    }

    [Fact]
    public void TheAgentPrompt_ShowsTheCategoryAndTheEffort_AfterTheSeverity()
    {
        var content = AgentPromptMarkdown.Content([F("PrRisk", "PrRisk-ChangedFilesOver") with { Message = "Too many files." }]);

        Assert.Contains("    - Minor · Maintainability · Larger change | PrRisk: Too many files.", content);
    }
}
