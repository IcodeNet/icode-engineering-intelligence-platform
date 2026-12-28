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
    // - Rule = <right-hand side>, where the right-hand side is a string literal, a string constant (of the same file for a bare name, the only constant of
    //   that name in the source for a dotted one) or one of AllowedRuleExpressions; anything else is unresolved and fails the scan;
    // - a constant whose name holds Rule;
    // - a literal finding id of a rule that is looked up by finding id (PrRisk-..., DependencyReview-...); an interpolated one ($"PrRisk-{...}") fails the scan.
    private static readonly Regex RuleAssignment = new(@"\bRule\s*=(?!=)\s*(?<rhs>[^,;\r\n}]+?)\s*(?=[,;\r\n}])", RegexOptions.CultureInvariant);
    private static readonly Regex RuleConstant = new(@"const\s+string\s+\w*Rule\w*\s*=\s*""(?<id>[^""]+)""", RegexOptions.CultureInvariant);
    private static readonly Regex StringConstant = new(@"const\s+string\s+(?<name>\w+)\s*=\s*""(?<value>[^""]*)""", RegexOptions.CultureInvariant);
    private static readonly Regex StringLiteral = new(@"^""(?<id>[^""]*)""$", RegexOptions.CultureInvariant);
    private static readonly Regex DottedName = new(@"^(?:\w+\.)*(?<name>\w+)$", RegexOptions.CultureInvariant);
    private static readonly Regex FindingIdLiteral = new(@"(?<!\$)""(?<id>(?:PrRisk|DependencyReview)-[A-Za-z]+)""", RegexOptions.CultureInvariant);
    private static readonly Regex FindingIdInterpolated = new(@"\$""(?:PrRisk|DependencyReview)-[^""]*""", RegexOptions.CultureInvariant);

    /// <summary>
    /// Right-hand sides of <c>Rule =</c> that the scan cannot resolve to one id and accepts, each for a reason: a rule chosen from constants that the scan reads
    /// anyway (<c>rule</c> in PrHygieneSkill), a rule named by the policy, a scanner or the AI model (custom rules, policy suppressions, SARIF ingest, AI review),
    /// and records other than a finding that copy a rule (fix artefacts, the dashboard record).
    /// </summary>
    private static readonly HashSet<string> AllowedRuleExpressions = new(StringComparer.Ordinal)
    {
        "rule", "rule.RuleName", "finding.Rule", "f.Rule",
        "IsValidRule(finding.Rule) ? finding.Rule : DefaultRule", "ReadString(item", "string.Equals(rule", "Text(item", "Clean(f.Rule)", "Clean(f.Rule) ?? \"\"",
    };

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "review-host", "src")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "review-host", "src");
    }

    private static List<(string Path, string Text)> ProductionSources()
    {
        var sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}ReviewHost.Tests{sep}", StringComparison.Ordinal) && !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal)
                && !f.EndsWith($"{sep}FindingTaxonomy.cs", StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => (f, File.ReadAllText(f)))
            .ToList();
    }

    private static Dictionary<string, string> ConstantsOf(string text)
    {
        var constants = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in StringConstant.Matches(text))
            constants.TryAdd(m.Groups["name"].Value, m.Groups["value"].Value);
        return constants;
    }

    /// <summary>The id a <c>Rule =</c> right-hand side names, or null when the scan cannot resolve it.</summary>
    private static string? Resolve(string rhs, Dictionary<string, string> local, Dictionary<string, HashSet<string>> global)
    {
        if (StringLiteral.Match(rhs) is { Success: true } literal)
            return literal.Groups["id"].Value;
        if (DottedName.Match(rhs) is not { Success: true } dotted)
            return null;
        var name = dotted.Groups["name"].Value;
        // A bare name is a constant of the same file or it is not resolved (it may be a property or a local); a dotted name is the only constant of that name.
        if (!rhs.Contains('.'))
            return local.TryGetValue(name, out var value) ? value : null;
        return global.TryGetValue(name, out var values) && values.Count == 1 ? values.First() : null;
    }

    /// <summary>
    /// Every rule id and every finding id of a rule looked up by finding id that the production code writes, read from the source, and the places the scan
    /// could not resolve. A new rule without an entry, or a rule the scan cannot read, fails <see cref="EveryRuleInTheSource_HasATableEntry"/>.
    /// </summary>
    internal static (SortedSet<string> Ids, List<string> Unresolved) RuleIdsInSource()
    {
        var sources = ProductionSources();
        var global = GlobalConstants(sources);
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        var unresolved = new List<string>();
        foreach (var (path, text) in sources)
            ScanFile(Path.GetFileName(path), text, global, ids, unresolved);
        return (ids, unresolved);
    }

    /// <summary>Every string constant of the production source, by name, with each value it has.</summary>
    private static Dictionary<string, HashSet<string>> GlobalConstants(List<(string Path, string Text)> sources)
    {
        var global = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (name, value) in sources.SelectMany(s => ConstantsOf(s.Text)))
        {
            if (!global.TryGetValue(name, out var values))
                global[name] = values = new HashSet<string>(StringComparer.Ordinal);
            values.Add(value);
        }
        return global;
    }

    /// <summary>Adds the ids that one source file writes to <paramref name="ids"/>, and the places it cannot resolve to <paramref name="unresolved"/>.</summary>
    private static void ScanFile(string where, string text, Dictionary<string, HashSet<string>> global, SortedSet<string> ids, List<string> unresolved)
    {
        var local = ConstantsOf(text);
        foreach (Match m in RuleAssignment.Matches(text))
        {
            var rhs = m.Groups["rhs"].Value;
            if (Resolve(rhs, local, global) is { } id)
                ids.Add(id);
            else if (!AllowedRuleExpressions.Contains(rhs))
                unresolved.Add($"{where}: Rule = {rhs}");
        }
        foreach (Match m in RuleConstant.Matches(text).Concat(FindingIdLiteral.Matches(text)))
            ids.Add(m.Groups["id"].Value);
        unresolved.AddRange(FindingIdInterpolated.Matches(text).Select(m => $"{where}: {m.Value}"));
    }

    [Fact]
    public void EveryRuleInTheSource_HasATableEntry()
    {
        var (ids, unresolved) = RuleIdsInSource();
        Assert.True(ids.Count >= 45, $"the source scan found only {ids.Count} ids: {string.Join(", ", ids)}");
        Assert.True(unresolved.Count == 0, "rule ids the scan cannot resolve (use a string constant, or add the expression to AllowedRuleExpressions with its reason): " + string.Join("; ", unresolved));

        // The rules looked up by finding id hold their ids in the table instead. AI-General is the default AI rule, which names no category.
        var missing = ids.Where(id => !FindingTaxonomy.FindingIdRules.Contains(id) && id != AiFindingValidator.DefaultRule && !FindingTaxonomy.Table.ContainsKey(id)).ToList();
        Assert.True(missing.Count == 0, "rules without a FindingTaxonomy.Table entry: " + string.Join(", ", missing));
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
