namespace ReviewHost.Core;

/// <summary>The type a policy key expects.</summary>
public enum PolicyKind
{
    /// <summary>A boolean spelling (see <see cref="PolicyLoader.ParseBool"/>). Unrecognised text is reported by the boolean warnings.</summary>
    Bool,
    /// <summary>A whole number.</summary>
    Int,
    /// <summary>A decimal number.</summary>
    Number,
    /// <summary>Any scalar, read as text.</summary>
    String,
    /// <summary>A list of scalars.</summary>
    StringList,
    /// <summary>A map of free-form names to scalars.</summary>
    StringMap,
    /// <summary>A map of free-form names to lists of scalars, such as <c>templates.areas</c> (area name to path globs).</summary>
    ListMap,
    /// <summary>A map with the fixed keys in <see cref="PolicyNode.Children"/>.</summary>
    Object,
    /// <summary>A list of maps, each with the keys in <see cref="PolicyNode.Children"/>.</summary>
    ObjectList,
    /// <summary>A map of free-form names to maps, each with the keys in <see cref="PolicyNode.Children"/>.</summary>
    NamedObjects
}

/// <summary>One key of the policy file: its name, expected type and, for maps, the keys inside it.</summary>
public sealed record PolicyNode(string Name, PolicyKind Kind, IReadOnlyList<PolicyNode>? Children = null);

/// <summary>
/// The declarative table of every section and key the policy loaders read. <see cref="PolicyValidator"/> reports
/// anything outside it, and <c>review-host/policy/policy.schema.json</c> is kept in step with it by a test.
/// A change to a <c>PolicyLoader.Load*</c> method needs the matching change here and in the schema file.
/// </summary>
public static class PolicySchema
{
    private static PolicyNode B(string name) => new(name, PolicyKind.Bool);
    private static PolicyNode I(string name) => new(name, PolicyKind.Int);
    private static PolicyNode N(string name) => new(name, PolicyKind.Number);
    private static PolicyNode S(string name) => new(name, PolicyKind.String);
    private static PolicyNode L(string name) => new(name, PolicyKind.StringList);
    private static PolicyNode Obj(string name, params PolicyNode[] children) => new(name, PolicyKind.Object, children);
    private static PolicyNode Items(string name, params PolicyNode[] children) => new(name, PolicyKind.ObjectList, children);
    private static PolicyNode Named(string name, params PolicyNode[] children) => new(name, PolicyKind.NamedObjects, children);

    /// <summary>The policy file itself: <c>schemaVersion</c> and the sections.</summary>
    public static PolicyNode Root { get; } = Obj("",
        S("schemaVersion"),
        Obj("gate", S("failThreshold"), B("advisoryOnly"), B("newFindingsOnly"), I("pluginTimeoutSeconds")),
        Obj("architecture",
            S("matchMode"),
            Items("forbiddenDependencies", S("fromPathPrefix"), S("fromPrefix"), S("from"), S("toPrefix"), S("forbiddenTextPattern"), S("to"))),
        Obj("paths", L("exclude")),
        Obj("secretScan", B("enabled"), S("severity"), Items("patterns", S("id"), S("regex"), S("severity"), S("description")), L("excludePaths")),
        Obj("customRules",
            B("enabled"),
            Items("rules", S("id"), S("pattern"), L("include"), L("exclude"), S("severity"), S("message"), S("suggestion"), S("replacement"), B("addedLinesOnly"))),
        Obj("actionPinning", B("enabled"), S("severity"), L("allowedOwners"), B("honourLockfile")),
        Obj("testExpectation", B("enabled"), L("stacks"), L("watchPathPrefixes"), L("testPathPrefixes"), L("testFileNameRegexes")),
        Obj("changedLineCoverage", B("enabled"), N("minimumPercent"), S("severity"), L("reports"), L("exclude")),
        Obj("dependencyReview", B("enabled"), S("severity"), S("unknownLicenceSeverity"), L("allowedLicences"), L("deniedLicences"), L("deniedPackages"), L("exclude")),
        Obj("aiInventory", B("enabled"), L("exclude")),
        Obj("portability", L("platforms"), L("exclude")),
        Obj("prRisk",
            B("enabled"),
            I("warnIfChangedFilesOver"),
            I("warnIfDiffLinesOver"),
            L("warnIfDeletesUnderPaths"),
            I("warnIfComponentComplexityOver"),
            I("warnIfConditionalLogicOver"),
            I("warnIfBranchingLogicOver"),
            I("warnIfCyclomaticComplexityOver"),
            I("warnIfFunctionCyclomaticOver"),
            I("warnIfFunctionCognitiveOver"),
            I("warnIfFunctionConditionalOver"),
            I("warnIfFunctionBranchingOver"),
            I("warnIfDataApiDependencyFilesOver"),
            I("warnIfRiskScoreOver"),
            I("timeBudgetSeconds"),
            L("componentPathIndicators"),
            L("testPathIndicators"),
            L("apiPathIndicators"),
            L("criticalPathPrefixes"),
            Obj("dimensions", Named("analyzers", B("enabled"))),
            Obj("weights",
                N("componentComplexity"), N("filesTouched"), N("conditionalLogic"), N("branchingLogic"),
                N("cyclomaticComplexity"), N("dataApiDependency"), N("testImpact"), N("riskUnknowns"))),
        Items("suppressions", S("rule"), S("file"), S("reason"), S("expires")),
        Obj("inlineSuppressions", B("enabled")),
        Items("ingest", S("name"), S("path"), B("advisory"), S("scope"), I("maxFindings"), B("allowInlineSuppression"), B("secrets"),
            new PolicyNode("severityMap", PolicyKind.StringMap)),
        Named("plugins", B("enabled"), B("advisoryOnly")),
        Obj("ai",
            B("enabled"), S("provider"), S("model"), S("deployment"), S("baseUrl"), B("allowPrivateNetwork"), L("allowedHosts"), L("allowedProviders"), L("allowedModels"),
            Items("fallback", S("provider"), S("model"), S("baseUrl")), N("maxCostPerRun"), S("responseFormat"), I("timeoutSeconds"),
            I("maxTokens"), N("costBudgetPerRun"), S("promptVersion"), S("systemPrompt"),
            N("minConfidence"), N("costPerMillionInputTokens"), N("costPerMillionOutputTokens"), S("costCurrency"),
            new PolicyNode("systemPromptOverrides", PolicyKind.StringMap), Items("pathNotes", S("path"), S("note")),
            Obj("autofix", B("enabled"), I("maxFiles"), I("maxChangedLines"), I("lineWindow"), L("ciFiles"))),
        Obj("persistence", B("enabled"), S("containerName")),
        Obj("crossRepo",
            B("enabled"),
            Items("forbiddenCrossings", S("fromLayer"), S("toLayer"), S("fromPrefix"), S("toPrefix"))),
        Obj("businessContext",
            B("enabled"), B("workItemLinkCheckEnabled"), B("workItemRequireRef"), S("workItemBaseUrl"),
            B("fetchFullContext"), S("azureDevOpsOrg"), S("azureDevOpsProject")),
        Obj("prHygiene",
            Obj("title", S("mode"), B("enabled"), I("minLength"), S("pattern"), S("severity")),
            Obj("description", S("mode"), B("enabled"), I("minLength"), L("requiredLines"), Obj("template", B("enabled"), I("minSectionLength"), L("placeholders")), S("severity")),
            Obj("linkedWorkItem", S("mode"), B("enabled"), L("patterns"), S("severity")),
            Obj("linkedIssue", S("mode"), B("enabled"), L("allowedRepositories"), S("requiredLabel"), B("allowClosedCompleted"), B("requireClosingReference"), S("severity")),
            Obj("scope", S("mode"), B("enabled"), S("heading"), L("sources"), L("alwaysInScope"), B("requireDeclared"), I("maxFiles"), S("severity")),
            Obj("docstrings", S("mode"), B("enabled"), I("minCoverage"), L("excludePaths"), S("severity")),
            Obj("overrides", B("enabled"), L("checks"), L("allowedUsers"))),
        Obj("incidentFeedback", B("enabled"), S("incidentDataPath")),
        Obj("review", Obj("suggestions", B("enabled"))),
        Obj("report", Obj("annotations", S("minSeverity")), Obj("sequenceDiagram", B("enabled")), Obj("reviewEffort", B("enabled")), Obj("walkthrough", B("enabled")), Obj("relatedPullRequests", B("enabled")), Obj("preMergeChecks", B("enabled")), Obj("checkRuns", B("enabled")), Obj("mergeRisk", B("enabled")), Obj("securitySurface", B("enabled")), Obj("changeType", B("enabled")), Obj("reviewDetails", B("enabled")), Obj("agentPrompt", B("enabled")), Obj("sinceLastReview", B("enabled"))),
        Obj("dashboard", B("details")),
        Obj("templates",
            Obj("pullRequest", S("source"), S("path"), Items("sections", S("heading"), B("required"), S("hint"), S("placeholder"), L("checkboxes"))),
            Obj("issueForms", B("enabled"), S("directory"), L("forms")),
            new PolicyNode("areas", PolicyKind.ListMap)));

    /// <summary>
    /// Keys that no check reads. The validator reports each with <c>has no effect</c> instead of <c>unknown key</c>,
    /// and the loaders ignore them, so a policy that still carries one keeps working.
    /// </summary>
    public static IReadOnlySet<string> NoEffectKeys { get; } = new HashSet<string>(StringComparer.Ordinal) { "crossRepo.repositories" };

    /// <summary>The names of the sections the overlay merge works on (every top-level key except <c>schemaVersion</c>).</summary>
    public static IReadOnlyList<string> SectionNames { get; } =
        Root.Children!.Where(c => c.Name != "schemaVersion").Select(c => c.Name).ToArray();
}
