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

    // A rule id that a production source file writes: a Rule = "..." literal, a constant whose name holds Rule or RuleName, or a PrRisk finding id.
    private static readonly Regex RuleLiteral = new(@"\bRule\s*=\s*""(?<id>[^""]+)""", RegexOptions.CultureInvariant);
    private static readonly Regex RuleConstant = new(@"const\s+string\s+\w*Rule\w*\s*=\s*""(?<id>[^""]+)""", RegexOptions.CultureInvariant);
    private static readonly Regex PrRiskId = new(@"""(?<id>PrRisk-[A-Za-z]+)""", RegexOptions.CultureInvariant);

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "review-host", "src")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "review-host", "src");
    }

    /// <summary>Every rule id and PrRisk finding id that the production code writes, read from the source, so a new rule without an entry fails here.</summary>
    internal static SortedSet<string> RuleIdsInSource()
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories))
        {
            var sep = Path.DirectorySeparatorChar;
            if (file.Contains($"{sep}ReviewHost.Tests{sep}", StringComparison.Ordinal) || file.Contains($"{sep}obj{sep}", StringComparison.Ordinal)
                || file.EndsWith($"{sep}FindingTaxonomy.cs", StringComparison.Ordinal))
                continue;
            var text = File.ReadAllText(file);
            foreach (var regex in new[] { RuleLiteral, RuleConstant, PrRiskId })
                foreach (Match m in regex.Matches(text))
                    ids.Add(m.Groups["id"].Value);
        }
        return ids;
    }

    [Fact]
    public void EveryRuleInTheSource_HasATableEntry()
    {
        var ids = RuleIdsInSource();
        Assert.True(ids.Count >= 40, $"the source scan found only {ids.Count} ids: {string.Join(", ", ids)}");

        // PrRisk is one rule with many dimensions: its findings are keyed by id. AI-General is the default AI rule, which names no category.
        var missing = ids.Where(id => id != "PrRisk" && id != AiFindingValidator.DefaultRule && !FindingTaxonomy.Table.ContainsKey(id)).ToList();
        Assert.True(missing.Count == 0, "rules without a FindingTaxonomy.Table entry: " + string.Join(", ", missing));
    }

    [Fact]
    public void TheRuleConstants_HaveATableEntry()
    {
        string[] constants =
        [
            PrHygieneSkill.TitleRule, PrHygieneSkill.DescriptionRule, PrHygieneSkill.WorkItemRule, PrHygieneSkill.LinkedIssueRule,
            PrHygieneSkill.ScopeRule, PrHygieneSkill.DocstringsRule, ChangedLineCoverageSkill.RuleName, DependencyReviewSkill.RuleName,
            AiInventorySkill.RuleName, ActionPinningSkill.RuleName, GateLogic.ConfigurationRule, PluginRunner.PluginFailureRule,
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
    [InlineData("TestExpectation", null, FindingCategories.Tests, FixEfforts.Moderate)]
    [InlineData("PrHygiene-Title", null, FindingCategories.Governance, FixEfforts.QuickWin)]
    [InlineData("PrHygiene-Docstrings", null, FindingCategories.Documentation, FixEfforts.Moderate)]
    [InlineData("EIP-Config", null, FindingCategories.Configuration, FixEfforts.QuickWin)]
    [InlineData("PrRisk", "PrRisk-BlastRadius", FindingCategories.FunctionalCorrectness, FixEfforts.Moderate)]
    [InlineData("PrRisk", "PrRisk-TestImpactGap", FindingCategories.Tests, FixEfforts.Moderate)]
    [InlineData("PrRisk", "PrRisk-ChangedFilesOver", FindingCategories.Maintainability, FixEfforts.LargerChange)]
    [InlineData("PrRisk", "PrRisk-SomethingNew", FindingCategories.NotChecked, FixEfforts.Moderate)]
    [InlineData("Custom-no-console-log", null, FindingCategories.Governance, FixEfforts.QuickWin)]
    [InlineData("AI-Security", "AICodeReview-0", FindingCategories.Security, FixEfforts.Moderate)]
    [InlineData("AI-BugRisk", "AICodeReview-1", FindingCategories.FunctionalCorrectness, FixEfforts.Moderate)]
    [InlineData("AI-Performance", "AICodeReview-2", FindingCategories.Performance, FixEfforts.Moderate)]
    [InlineData("AI-General", "AICodeReview-3", FindingCategories.NotChecked, FixEfforts.Moderate)]
    [InlineData("SecretScan", "AICodeReview-4", FindingCategories.NotChecked, FixEfforts.Moderate)]
    [InlineData("gitleaks.generic-api-key", "SarifIngest-gitleaks.generic-api-key", FindingCategories.NotChecked, FixEfforts.Moderate)]
    [InlineData("semgrep.ingest-incomplete", "SarifIngest-semgrep.ingest-incomplete", FindingCategories.Configuration, FixEfforts.Moderate)]
    [InlineData("Acme-Unknown", null, FindingCategories.NotChecked, FixEfforts.Moderate)]
    public void Classify_UsesTheKeyOfTheFinding(string rule, string? id, string category, string effort)
    {
        Assert.Equal(new FindingClass(category, effort), FindingTaxonomy.Classify(F(rule, id)));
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
