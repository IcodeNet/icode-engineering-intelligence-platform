using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// The fixed categories of a finding: what kind of problem it is. <see cref="Finding.Category"/> stays the free text that each check sets;
/// <see cref="FindingTaxonomy"/> maps every finding to one of these values, which <c>findings.json</c> writes as <c>standardCategory</c>.
/// </summary>
public static class FindingCategories
{
    /// <summary>The code may not do what it should: a contract, a caller, a deleted path or a likely bug.</summary>
    public const string FunctionalCorrectness = "Functional correctness";

    /// <summary>A secret, a dependency, an unpinned action or another way into the system.</summary>
    public const string Security = "Security";

    /// <summary>The code is harder to read, change or own than it needs to be: complexity, size, layering.</summary>
    public const string Maintainability = "Maintainability";

    /// <summary>The code may be slow or use too much.</summary>
    public const string Performance = "Performance";

    /// <summary>A test, or test coverage, is missing for the change.</summary>
    public const string Tests = "Tests";

    /// <summary>Documentation, such as docstrings, is missing.</summary>
    public const string Documentation = "Documentation";

    /// <summary>The EIP policy, the scanner set-up or a run of EIP itself needs attention.</summary>
    public const string Configuration = "Configuration";

    /// <summary>A team or organisation rule: pull request text, work items, ownership, templates, custom rules and the AI use inventory.</summary>
    public const string Governance = "Governance";

    /// <summary>EIP has no entry for the rule, such as a scanner rule it ingested or an AI rule that names no category.</summary>
    public const string NotChecked = "Not checked";

    /// <summary>Every category, in the order the docs list them.</summary>
    public static readonly IReadOnlyList<string> All =
        [FunctionalCorrectness, Security, Maintainability, Performance, Tests, Documentation, Configuration, Governance, NotChecked];
}

/// <summary>The fixed fix efforts of a finding: how much work the fix is. <c>findings.json</c> writes the value as <c>fixEffort</c>.</summary>
public static class FixEfforts
{
    /// <summary>A fix of a few lines, or one that EIP proposes as a patch.</summary>
    public const string QuickWin = "Quick win";

    /// <summary>A focused change: a test to write, a function to split, a dependency to replace.</summary>
    public const string Moderate = "Moderate";

    /// <summary>A change across a design or a large function, such as splitting a pull request or a function far over its limits.</summary>
    public const string LargerChange = "Larger change";

    /// <summary>Every fix effort, smallest first.</summary>
    public static readonly IReadOnlyList<string> All = [QuickWin, Moderate, LargerChange];
}

/// <summary>The fixed category and the fix effort of one finding.</summary>
public sealed record FindingClass(string Category, string FixEffort);

/// <summary>
/// Maps a finding to a fixed category and a fix effort, deterministically, from one table (<see cref="Table"/>). The key of a finding
/// (<see cref="KeyOf"/>) is, in this order:
/// <list type="number">
/// <item>an AI review finding (id <c>AICodeReview-</c>): its rule when the rule starts with <c>AI-</c> and the table has it, else <see cref="AiUnknownKey"/>;</item>
/// <item>an ingested scanner result (id <c>SarifIngest-</c>): <see cref="IngestIncompleteKey"/> for the finding that says the results were not fully read
/// (its rule ends with <c>.ingest-incomplete</c> and it has <see cref="Finding.AlwaysGates"/>, so a scanner rule of that name does not count),
/// <see cref="IngestSecretKey"/> for a secret, else <see cref="IngestOtherKey"/>;</item>
/// <item>a <c>PrRisk</c> or <c>DependencyReview</c> finding (<see cref="FindingIdRules"/>): its finding id, such as <c>PrRisk-BlastRadius</c> or
/// <c>DependencyReview-DeniedLicence</c>, because one rule holds findings of different kinds;</item>
/// <item>a custom rule (rule <c>Custom-</c>, from <c>customRules</c>): <see cref="CustomRuleKey"/>;</item>
/// <item>any other finding: its rule.</item>
/// </list>
/// A key the table does not have gives <see cref="FindingCategories.NotChecked"/> and <see cref="FixEfforts.Moderate"/>.
/// The fix effort of the table then gives way to two rules (<see cref="EffortOf"/>): a finding with a deterministic patch (<see cref="Finding.Fix"/>)
/// is a <see cref="FixEfforts.QuickWin"/>, and a function over its per-function limits is a <see cref="FixEfforts.LargerChange"/> when
/// <see cref="Finding.OverLimitRatio"/> is above <see cref="LargerChangeRatio"/>.
/// </summary>
public static class FindingTaxonomy
{
    /// <summary>The key of an AI review finding whose rule the table does not have.</summary>
    public const string AiUnknownKey = "AI-*";

    /// <summary>The key of every custom rule (<c>Custom-&lt;id&gt;</c>).</summary>
    public const string CustomRuleKey = "Custom-*";

    /// <summary>The key of the finding that says a gating scanner source was not fully read (<c>&lt;source&gt;.ingest-incomplete</c>).</summary>
    public const string IngestIncompleteKey = "SarifIngest:incomplete";

    /// <summary>The key of an ingested secret-scanner result (<see cref="Finding.IsSecret"/>).</summary>
    public const string IngestSecretKey = "SarifIngest:secret";

    /// <summary>The key of any other ingested scanner result: EIP does not know the scanner's rule.</summary>
    public const string IngestOtherKey = "SarifIngest:other";

    /// <summary>
    /// A function whose worst metric is more than this many times its per-function limit is a <see cref="FixEfforts.LargerChange"/>;
    /// at or below it, a <see cref="FixEfforts.Moderate"/>. With the default limit of 15, a cyclomatic complexity of 23 is a larger change and 22 is moderate.
    /// </summary>
    public const double LargerChangeRatio = 1.5;

    /// <summary>The finding id of a function over its per-function limits (<c>AstFindingBuilder.FunctionFindingId</c>).</summary>
    public const string FunctionComplexityId = "PrRisk-FunctionComplexity";

    /// <summary>The rules whose findings are looked up by finding id, because one rule holds findings of different kinds.</summary>
    public static readonly IReadOnlySet<string> FindingIdRules = new HashSet<string>(StringComparer.Ordinal) { "PrRisk", "DependencyReview" };

    private const string AiIdPrefix = "AICodeReview-";
    private const string IngestIdPrefix = "SarifIngest-";
    private const string IngestIncompleteSuffix = ".ingest-incomplete";

    private static FindingClass C(string category, string effort) => new(category, effort);

    /// <summary>The one table from a finding's key (<see cref="KeyOf"/>) to its fixed category and its fix effort before the effort rules.</summary>
    public static readonly IReadOnlyDictionary<string, FindingClass> Table = new Dictionary<string, FindingClass>(StringComparer.Ordinal)
    {
        // Deterministic checks, by rule id.
        ["SecretScan"] = C(FindingCategories.Security, FixEfforts.Moderate),
        ["ActionPinning"] = C(FindingCategories.Security, FixEfforts.QuickWin),
        ["DependencyReview-Changes"] = C(FindingCategories.Security, FixEfforts.Moderate),
        ["DependencyReview-DeniedPackage"] = C(FindingCategories.Security, FixEfforts.Moderate),
        ["DependencyReview-DeniedLicence"] = C(FindingCategories.Governance, FixEfforts.Moderate),
        ["DependencyReview-LicenceNotAllowed"] = C(FindingCategories.Governance, FixEfforts.Moderate),
        ["DependencyReview-UnknownLicence"] = C(FindingCategories.Governance, FixEfforts.QuickWin),
        ["ArchitectureBoundary"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["CrossRepo-BoundaryViolation"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["TestExpectation"] = C(FindingCategories.Tests, FixEfforts.Moderate),
        ["ChangedLineCoverage"] = C(FindingCategories.Tests, FixEfforts.Moderate),
        ["WorkItemLinkage"] = C(FindingCategories.Governance, FixEfforts.QuickWin),
        ["WorkItemContext"] = C(FindingCategories.Configuration, FixEfforts.QuickWin),
        ["PrHygiene-Title"] = C(FindingCategories.Governance, FixEfforts.QuickWin),
        ["PrHygiene-Description"] = C(FindingCategories.Governance, FixEfforts.QuickWin),
        ["PrHygiene-WorkItem"] = C(FindingCategories.Governance, FixEfforts.QuickWin),
        ["PrHygiene-LinkedIssue"] = C(FindingCategories.Governance, FixEfforts.QuickWin),
        ["PrHygiene-Scope"] = C(FindingCategories.Governance, FixEfforts.Moderate),
        ["PrHygiene-Docstrings"] = C(FindingCategories.Documentation, FixEfforts.Moderate),
        ["AiInventory"] = C(FindingCategories.Governance, FixEfforts.QuickWin),
        ["Portability"] = C(FindingCategories.FunctionalCorrectness, FixEfforts.QuickWin),
        ["Templates"] = C(FindingCategories.Governance, FixEfforts.QuickWin),
        ["EIP-Policy-Lock"] = C(FindingCategories.Governance, FixEfforts.QuickWin),
        ["EIP-Config"] = C(FindingCategories.Configuration, FixEfforts.QuickWin),
        ["PluginFailure"] = C(FindingCategories.Configuration, FixEfforts.Moderate),
        [CustomRuleKey] = C(FindingCategories.Governance, FixEfforts.QuickWin),

        // PrRisk, by finding id: one rule with many dimensions.
        ["PrRisk-FunctionComplexity"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["PrRisk-CyclomaticComplexity"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["PrRisk-CognitiveComplexity"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["PrRisk-ConditionalLogic"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["PrRisk-BranchingLogic"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["PrRisk-NestingDepth"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["PrRisk-ComponentComplexity"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["PrRisk-HotspotChurn"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["PrRisk-ChangedFilesOver"] = C(FindingCategories.Maintainability, FixEfforts.LargerChange),
        ["PrRisk-DiffLinesOver"] = C(FindingCategories.Maintainability, FixEfforts.LargerChange),
        ["PrRisk-BlastRadius"] = C(FindingCategories.FunctionalCorrectness, FixEfforts.Moderate),
        ["PrRisk-InterfaceChangeRisk"] = C(FindingCategories.FunctionalCorrectness, FixEfforts.Moderate),
        ["PrRisk-DataApiDependency"] = C(FindingCategories.FunctionalCorrectness, FixEfforts.Moderate),
        ["PrRisk-DeletesUnderPath"] = C(FindingCategories.FunctionalCorrectness, FixEfforts.Moderate),
        ["PrRisk-RiskUnknowns"] = C(FindingCategories.FunctionalCorrectness, FixEfforts.Moderate),
        ["PrRisk-RiskScore"] = C(FindingCategories.FunctionalCorrectness, FixEfforts.Moderate),
        ["PrRisk-TestImpactGap"] = C(FindingCategories.Tests, FixEfforts.Moderate),
        ["PrRisk-OwnershipDispersion"] = C(FindingCategories.Governance, FixEfforts.Moderate),
        ["PrRisk-DimensionSkipped"] = C(FindingCategories.Configuration, FixEfforts.QuickWin),

        // AI review, by the rule ids that the built-in prompt asks for.
        ["AI-Security"] = C(FindingCategories.Security, FixEfforts.Moderate),
        ["AI-BugRisk"] = C(FindingCategories.FunctionalCorrectness, FixEfforts.Moderate),
        ["AI-Performance"] = C(FindingCategories.Performance, FixEfforts.Moderate),
        ["AI-Maintainability"] = C(FindingCategories.Maintainability, FixEfforts.Moderate),
        ["AI-Style"] = C(FindingCategories.Maintainability, FixEfforts.QuickWin),
        [AiUnknownKey] = C(FindingCategories.NotChecked, FixEfforts.Moderate),

        // Ingested scanner results.
        [IngestIncompleteKey] = C(FindingCategories.Configuration, FixEfforts.Moderate),
        [IngestSecretKey] = C(FindingCategories.Security, FixEfforts.Moderate),
        [IngestOtherKey] = C(FindingCategories.NotChecked, FixEfforts.Moderate),
    };

    /// <summary>The class of a key the table does not have.</summary>
    public static readonly FindingClass Unknown = C(FindingCategories.NotChecked, FixEfforts.Moderate);

    /// <summary>The fixed category and the fix effort of <paramref name="finding"/>.</summary>
    public static FindingClass Classify(Finding finding)
    {
        var entry = Table.TryGetValue(KeyOf(finding), out var found) ? found : Unknown;
        return entry with { FixEffort = EffortOf(finding, entry.FixEffort) };
    }

    /// <summary>The table key of <paramref name="finding"/>; see the class summary for the order.</summary>
    public static string KeyOf(Finding finding)
    {
        var rule = finding.Rule ?? "";
        if (finding.Id.StartsWith(AiIdPrefix, StringComparison.Ordinal))
            return rule.StartsWith("AI-", StringComparison.Ordinal) && Table.ContainsKey(rule) ? rule : AiUnknownKey;
        if (finding.Id.StartsWith(IngestIdPrefix, StringComparison.Ordinal))
            return IngestKey(finding, rule);
        if (FindingIdRules.Contains(rule))
            return finding.Id;
        return rule.StartsWith("Custom-", StringComparison.Ordinal) ? CustomRuleKey : rule;
    }

    private static string IngestKey(Finding finding, string rule)
    {
        if (finding.AlwaysGates && rule.EndsWith(IngestIncompleteSuffix, StringComparison.Ordinal))
            return IngestIncompleteKey;
        return finding.IsSecret ? IngestSecretKey : IngestOtherKey;
    }

    /// <summary>
    /// The fix effort after the effort rules: a deterministic patch makes a <see cref="FixEfforts.QuickWin"/>; a function over its limits by more
    /// than <see cref="LargerChangeRatio"/> makes a <see cref="FixEfforts.LargerChange"/>; otherwise <paramref name="tableEffort"/>.
    /// </summary>
    public static string EffortOf(Finding finding, string tableEffort)
    {
        if (finding.Fix != null)
            return FixEfforts.QuickWin;
        if (finding.OverLimitRatio is { } ratio && ratio > LargerChangeRatio)
            return FixEfforts.LargerChange;
        return tableEffort;
    }
}
