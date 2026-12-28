// Plugin-specific policy config types (architecture, secretScan, testExpectation, prRisk).

using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>One forbidden dependency rule: files under FromPrefix must not reference ToPrefix.</summary>
public sealed record ArchitectureRule(string FromPrefix, string ToPrefix);

/// <summary>How an architecture rule finds a reference to its target.</summary>
public enum ArchitectureMatchMode
{
    /// <summary>The changed file contains the target text anywhere.</summary>
    Substring,
    /// <summary>An import statement on an added line of a supported language names the target; other languages fall back to <see cref="Substring"/>.</summary>
    Imports
}

public sealed record ArchitectureConfig
{
    public IReadOnlyList<ArchitectureRule> ForbiddenDependencies { get; init; } = Array.Empty<ArchitectureRule>();

    /// <summary>The <c>architecture.matchMode</c> key; <see cref="ArchitectureMatchMode.Substring"/> when absent or not recognised.</summary>
    public ArchitectureMatchMode MatchMode { get; init; } = ArchitectureMatchMode.Substring;

    /// <summary>Problems found while reading the section.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// One secret pattern of <c>secretScan.patterns</c>. <paramref name="Severity"/> overrides <c>secretScan.severity</c> for the findings of this pattern; <paramref name="Description"/> says
/// what the pattern matches, for the people who read the policy, and is not written to any artefact.
/// </summary>
public sealed record SecretPattern(string Id, string Regex, Severity? Severity = null, string? Description = null);

public static class SecretScanLimits
{
    /// <summary>Time allowed for one pattern over one line. The built-in patterns are linear and finish in microseconds; a pattern that runs past this is skipped for the line.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
}

public sealed record SecretScanConfig
{
    public bool Enabled { get; init; } = true;
    public Severity Severity { get; init; } = Severity.Blocker;
    public IReadOnlyList<SecretPattern> Patterns { get; init; } = Array.Empty<SecretPattern>();

    /// <summary>
    /// Path globs the secret scan skips (<c>secretScan.excludePaths</c>, the dialect of <see cref="CustomRuleGlob"/>). Empty by default: the scan reads every changed file,
    /// including those that <c>paths.exclude</c> removes from the other checks, because a secret in a generated file leaks all the same.
    /// </summary>
    public IReadOnlyList<string> ExcludePaths { get; init; } = Array.Empty<string>();

    /// <summary>Problems found while reading the section.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// The <c>changedLineCoverage</c> policy section: the share of the pull request's added or changed executable lines that a coverage report
/// from the caller's own test job marks as run. Off by default, so a policy without the section changes nothing. The Review Host never runs tests.
/// </summary>
public sealed record ChangedLineCoverageConfig
{
    /// <summary>The report globs used when the policy does not set <c>reports</c>.</summary>
    public static IReadOnlyList<string> DefaultReports { get; } = ["coverage/**/*cobertura*.xml", "coverage/**/lcov.info"];

    /// <summary>The minimum used when the policy does not set a valid <c>minimumPercent</c>.</summary>
    public const double DefaultMinimumPercent = 80;

    /// <summary>Whether the check runs. Default false.</summary>
    public bool Enabled { get; init; }
    /// <summary>The lowest share, from 0 to 100, of the changed executable lines that the tests must run. Below it, one finding at <see cref="Severity"/>. Default 80.</summary>
    public double MinimumPercent { get; init; } = DefaultMinimumPercent;
    /// <summary>Severity of the finding for coverage below the minimum. Default Major.</summary>
    public Severity Severity { get; init; } = Severity.Major;
    /// <summary>Globs, from the repository root, of the coverage reports to read (Cobertura XML or LCOV). Default <see cref="DefaultReports"/>.</summary>
    public IReadOnlyList<string> Reports { get; init; } = DefaultReports;
    /// <summary>Globs of changed files whose lines are not counted, for example generated code or database migrations. Empty by default.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = Array.Empty<string>();
    /// <summary>Problems found while reading the section; the check still runs with the defaults for those keys.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// The <c>dependencyReview</c> policy section: the packages that a pull request adds, removes or changes in the lockfiles it changes, checked against
/// licence and package lists. Off by default, so a policy without the section changes nothing. Licences come only from what a lockfile carries;
/// the Review Host never looks a package up on the network.
/// </summary>
public sealed record DependencyReviewConfig
{
    /// <summary>
    /// Most entries read from each list key. A policy list is typed by people, so 500 is far more than any real allow or deny list, and the cap keeps a
    /// policy from a pull request head from making every package check walk a very long list.
    /// </summary>
    public const int MaxListEntries = 500;

    /// <summary>Whether the check runs. Default false.</summary>
    public bool Enabled { get; init; }
    /// <summary>Severity of a finding for a denied package, a denied licence or a licence outside <see cref="AllowedLicences"/>. Default Major.</summary>
    public Severity Severity { get; init; } = Severity.Major;
    /// <summary>Severity of the finding that lists the packages whose licence the lockfile does not give, when <see cref="AllowedLicences"/> is set. Default Info.</summary>
    public Severity UnknownLicenceSeverity { get; init; } = Severity.Info;
    /// <summary>SPDX licence identifiers (for example <c>MIT</c>) that are allowed, letter case ignored. Empty: every licence that is not denied is allowed.</summary>
    public IReadOnlyList<string> AllowedLicences { get; init; } = Array.Empty<string>();
    /// <summary>SPDX licence identifiers that are denied, letter case ignored. Empty by default.</summary>
    public IReadOnlyList<string> DeniedLicences { get; init; } = Array.Empty<string>();
    /// <summary>Package names that are denied: a bare name for any ecosystem, or <c>npm:</c>, <c>nuget:</c> or <c>pip:</c> before the name for one. Empty by default.</summary>
    public IReadOnlyList<string> DeniedPackages { get; init; } = Array.Empty<string>();
    /// <summary>Globs of lockfiles that are not read, for example test fixtures. Empty by default.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = Array.Empty<string>();
    /// <summary>Problems found while reading the section; the check still runs with the defaults for those keys.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// The <c>aiInventory</c> policy section: an Info finding for each changed file whose added lines import an AI provider's SDK (software development kit, the code
/// library for its service), name a model, or configure an MCP (Model Context Protocol) server, and for each MCP server configuration file the pull request adds.
/// Off by default, so a policy without the section changes nothing. Its findings are Info, so they never gate a merge.
/// </summary>
public sealed record AiInventoryConfig
{
    /// <summary>Whether the check runs. Default false.</summary>
    public bool Enabled { get; init; }
    /// <summary>Globs of changed files that are not read, for example test fixtures. Empty by default. <c>paths.exclude</c> also applies.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = Array.Empty<string>();
    /// <summary>Problems found while reading the section; the check still runs with the defaults for those keys.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// The <c>portability</c> policy section: a Minor finding for each added line of a test file that uses something whose result differs between operating
/// systems (a path root, the path separator, a drive letter or a <c>/tmp</c> path written in a string, or two file names that differ only in letter case)
/// when the test has no platform guard. Off by default: the check runs only when <see cref="Platforms"/> names two or more of the platforms it knows.
/// </summary>
public sealed record PortabilityConfig
{
    /// <summary>The platform names the section accepts, in lower case.</summary>
    public static IReadOnlyList<string> KnownPlatforms { get; } = ["linux", "windows", "macos"];

    /// <summary>The platforms the project supports, each once, from <see cref="KnownPlatforms"/>. Empty by default, so the check is off.</summary>
    public IReadOnlyList<string> Platforms { get; init; } = Array.Empty<string>();
    /// <summary>Globs of changed files that are not read, for example test fixtures. Empty by default. <c>paths.exclude</c> also applies.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = Array.Empty<string>();
    /// <summary>Problems found while reading the section; the check still runs with the defaults for those keys.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>True when <see cref="Platforms"/> names two or more platforms, so there is something to compare.</summary>
    public bool Enabled => Platforms.Count >= 2;

    /// <summary>True when Windows and Linux or macOS are both named: path roots, separators, drive letters and <c>/tmp</c> differ between them.</summary>
    public bool ChecksPathShape => Platforms.Contains("windows") && (Platforms.Contains("linux") || Platforms.Contains("macos"));

    /// <summary>True when Linux and Windows or macOS are both named: Linux file names are case-sensitive, and by default Windows and macOS ones are not.</summary>
    public bool ChecksLetterCase => Platforms.Contains("linux") && (Platforms.Contains("windows") || Platforms.Contains("macos"));
}

/// <summary>
/// The <c>actionPinning</c> policy section: GitHub Actions references in changed workflow and composite action files must name a full commit SHA.
/// Off by default, so a policy without the section changes nothing.
/// </summary>
public sealed record ActionPinningConfig
{
    /// <summary>Whether the check runs. Default false.</summary>
    public bool Enabled { get; init; }
    /// <summary>Severity of each finding. Default Major.</summary>
    public Severity Severity { get; init; } = Severity.Major;
    /// <summary>Owners (the part before the first <c>/</c>) whose actions may name a tag or branch, compared without regard to letter case. Empty by default.</summary>
    public IReadOnlyList<string> AllowedOwners { get; init; } = Array.Empty<string>();
    /// <summary>When true (default) and the checkout has a readable Actions lockfile (<c>.github/workflows/actions.lock</c>), the action references of the workflow files named in its <c>workflows</c> section are not checked, because the lockfile records the commit that runs. Calls to reusable workflows in other repositories, <c>docker://</c> images and <c>uses</c> values the check cannot read in those files are still checked, because the lockfile pins action commits, neither of the first two has one, and it cannot vouch for a value the check cannot read. A lockfile that the pull request adds, changes or renames is not trusted: the version on the base commit is used, or nothing is skipped when there is none.</summary>
    public bool HonourLockfile { get; init; } = true;
}

public sealed record TestExpectationConfig
{
    /// <summary>
    /// The file name patterns that count as a test file when <c>testFileNameRegexes</c> is empty: C# and other .NET (<c>OrderTests.cs</c>), Java, Kotlin and Scala
    /// (<c>OrderTest.java</c>, <c>TestOrder.java</c>, <c>OrderTestCase.java</c>, <c>OrderIT.java</c>, <c>OrderSpec.scala</c>), Python (<c>test_order.py</c>, <c>order_test.py</c>),
    /// Go (<c>order_test.go</c>), JavaScript and TypeScript (<c>order.test.ts</c>, <c>order.spec.js</c>, <c>order.cy.ts</c>) and Ruby (<c>order_spec.rb</c>, <c>order_test.rb</c>, <c>test_order.rb</c>).
    /// Each is matched against the file name, not the path, and is case-sensitive. An interface named <c>ITest</c>, <c>ITests</c>, <c>ISpec</c> or <c>ISpecs</c> is not a test.
    /// </summary>
    public static IReadOnlyList<string> DefaultTestFileNameRegexes { get; } =
    [
        @"(?<!^I)(Tests?|Specs?)\.(cs|fs|vb)$",
        @"(?<!^I)(Tests?|TestCase|[a-z0-9]IT|Spec)\.(java|kt|kts|scala)$",
        @"^Test[A-Z0-9_].*\.(java|kt|kts|scala)$",
        @"^test_.+\.py$",
        @"_tests?\.py$",
        @"_test\.go$",
        @"\.(test|spec|cy)\.(js|jsx|mjs|cjs|ts|tsx|mts|cts)$",
        @"_(spec|test)\.rb$",
        @"^test_.+\.rb$"
    ];

    /// <summary>
    /// The patterns that count a file as a test file by its whole repository-relative path (with <c>/</c> separators) when <c>testFileNameRegexes</c> is empty: every JavaScript or
    /// TypeScript file under a <c>__tests__</c> folder (<c>src/__tests__/order.ts</c>), as Jest treats it. Case-sensitive.
    /// </summary>
    public static IReadOnlyList<string> DefaultTestFilePathRegexes { get; } =
    [
        @"(^|/)__tests__/.+\.(js|jsx|mjs|cjs|ts|tsx|mts|cts)$"
    ];

    public bool Enabled { get; init; }

    /// <summary>
    /// The <c>stacks</c> of the policy, as written (see <see cref="TestExpectationStacks"/>). With a stack, a changed source file of the stack (no test file of the stack) is a watched change,
    /// a changed test file of the stack is a test change, and empty <c>watchPathPrefixes</c> or <c>testPathPrefixes</c> mean the whole repository; a prefix that is set narrows the match.
    /// </summary>
    public IReadOnlyList<string> Stacks { get; init; } = Array.Empty<string>();

    /// <summary>The stacks that <see cref="Stacks"/> names. A name that no stack has is ignored; <see cref="UnknownStacks"/> lists it.</summary>
    public IReadOnlyList<TestExpectationStack> ResolvedStacks => TestExpectationStacks.Resolve(Stacks, out _);

    /// <summary>The names in <see cref="Stacks"/> that no stack has.</summary>
    public IReadOnlyList<string> UnknownStacks
    {
        get
        {
            TestExpectationStacks.Resolve(Stacks, out var unknown);
            return unknown;
        }
    }

    public IReadOnlyList<string> WatchPathPrefixes { get; init => field = PathPrefixes.Trimmed(value); } = Array.Empty<string>();
    public IReadOnlyList<string> TestPathPrefixes { get; init => field = PathPrefixes.Trimmed(value); } = Array.Empty<string>();
    /// <summary>The <c>testFileNameRegexes</c> of the policy. Empty means <see cref="DefaultTestFileNameRegexes"/>; read <see cref="EffectiveTestFileNameRegexes"/>.</summary>
    public IReadOnlyList<string> TestFileNameRegexes { get; init; } = Array.Empty<string>();

    /// <summary>The patterns that decide whether a file is a test file: the configured ones, or <see cref="DefaultTestFileNameRegexes"/> when none is configured.</summary>
    public IReadOnlyList<string> EffectiveTestFileNameRegexes => TestFileNameRegexes.Count > 0 ? TestFileNameRegexes : DefaultTestFileNameRegexes;

    /// <summary>The patterns matched against the whole path: <see cref="DefaultTestFilePathRegexes"/> when no <c>testFileNameRegexes</c> is configured, else none (the configured patterns replace every built-in pattern).</summary>
    public IReadOnlyList<string> EffectiveTestFilePathRegexes => TestFileNameRegexes.Count > 0 ? Array.Empty<string>() : DefaultTestFilePathRegexes;
}

public sealed record PrRiskConfig
{
    public bool Enabled { get; init; } = true;
    public int WarnIfChangedFilesOver { get; init; } = 50;
    public int WarnIfDiffLinesOver { get; init; } = 1500;
    public IReadOnlyList<string> WarnIfDeletesUnderPaths { get; init => field = PathPrefixes.Trimmed(value); } = Array.Empty<string>();
    public int WarnIfComponentComplexityOver { get; init; } = 20;
    public int WarnIfConditionalLogicOver { get; init; } = 20;
    public int WarnIfBranchingLogicOver { get; init; } = 10;
    public int WarnIfCyclomaticComplexityOver { get; init; } = 30;
    /// <summary>A function's own cyclomatic complexity above this value is a finding. Unlike <see cref="WarnIfCyclomaticComplexityOver"/>, which scores the PR total, it applies to one function.</summary>
    public int WarnIfFunctionCyclomaticOver { get; init; } = 15;
    /// <summary>A function's own cognitive complexity above this value is a finding.</summary>
    public int WarnIfFunctionCognitiveOver { get; init; } = 15;
    /// <summary>A function's own count of decision points and logical operators above this value is a finding.</summary>
    public int WarnIfFunctionConditionalOver { get; init; } = 15;
    /// <summary>A function's own count of return, throw, break and continue statements (and yield in C# and Java) above this value is a finding.</summary>
    public int WarnIfFunctionBranchingOver { get; init; } = 15;
    public int WarnIfDataApiDependencyFilesOver { get; init; } = 3;
    public int WarnIfRiskScoreOver { get; init; } = 70;
    /// <summary>Wall-clock budget in seconds for one PR risk run. When it is used up, the analyzers that walk the tree or run git (blast radius, hotspot churn) that have not run yet are skipped with a note. Zero or less means no budget. The default of 25 stays under the 30 seconds of <c>gate.pluginTimeoutSeconds</c>, which stops the whole PrRisk plugin.</summary>
    public int TimeBudgetSeconds { get; init; } = 25;
    public IReadOnlyList<string> ComponentPathIndicators { get; init; } = new[] { ".tsx", ".jsx", ".vue", ".svelte", "components" };
    public IReadOnlyList<string> TestPathIndicators { get; init; } = new[] { "test", "tests", "spec", "__tests__" };
    public IReadOnlyList<string> ApiPathIndicators { get; init; } = new[] { "api", "client", "controller", "endpoint", "contract", "swagger", "openapi" };
    public IReadOnlyList<string> CriticalPathPrefixes { get; init => field = PathPrefixes.Trimmed(value); } = Array.Empty<string>();
    /// <summary>Per-dimension enable. Key = analyzer Name (e.g. FilesTouched). Missing or true = enabled.</summary>
    public IReadOnlyDictionary<string, bool> DimensionAnalyzersEnabled { get; init; } = new Dictionary<string, bool>();
    public PrRiskDimensionWeights Weights { get; init; } = new();
}

public sealed record PrRiskDimensionWeights
{
    public double ComponentComplexity { get; init; } = 0.12;
    public double FilesTouched { get; init; } = 0.16;
    public double ConditionalLogic { get; init; } = 0.12;
    public double BranchingLogic { get; init; } = 0.10;
    public double CyclomaticComplexity { get; init; } = 0.14;
    public double DataApiDependency { get; init; } = 0.12;
    public double TestImpact { get; init; } = 0.14;
    public double RiskUnknowns { get; init; } = 0.10;
}

/// <summary>The values of <c>ai.responseFormat</c>.</summary>
public static class AiResponseFormats
{
    public const string JsonSchema = "json-schema";
    public const string JsonObject = "json-object";
    public const string None = "none";

    /// <summary>True for one of the three values, in lower case.</summary>
    public static bool IsKnown(string? value) => value is JsonSchema or JsonObject or None;

    /// <summary>The value in canonical form (trimmed, lower case); a missing or unknown value is <see cref="JsonObject"/>.</summary>
    public static string Normalise(string? value)
    {
        var text = value?.Trim().ToLowerInvariant();
        return IsKnown(text) ? text! : JsonObject;
    }
}

/// <summary>
/// One entry of <c>ai.fallback</c>: a provider and model that serve the review when the one before it fails with a timeout, HTTP 429, an HTTP 5xx status
/// or a network failure. <paramref name="Provider"/> is trimmed and lower-case; <paramref name="BaseUrl"/> is null when the entry names none.
/// </summary>
public sealed record AiFallbackEntry(string Provider, string Model, string? BaseUrl = null);

/// <summary>
/// The <c>ai.autofix</c> settings of the AI fix command (<c>docs/design/ai-autofix.md</c>, The setting). <c>ReviewHost --fix</c> refuses a run unless
/// <see cref="Enabled"/> is true, and takes its limits from here, each kept within its hard maximum.
/// </summary>
public sealed record AutofixConfig
{
    /// <summary>The most files one run may change, whatever the policy says: one review holds at most 20 suggestions.</summary>
    public const int HardMaxFiles = 20;

    /// <summary>The most changed lines one run may hold, whatever the policy says: 20 findings of at most 40 changed lines each.</summary>
    public const int HardMaxChangedLines = 800;

    /// <summary>The widest line window, whatever the policy says (the design note's open question on how far a patch may reach).</summary>
    public const int HardMaxLineWindow = 10;

    public const int DefaultMaxFiles = 5;
    public const int DefaultMaxChangedLines = 100;
    public const int DefaultLineWindow = 3;

    /// <summary><c>ai.autofix.enabled</c>: false unless the policy sets it to a recognised true value.</summary>
    public bool Enabled { get; init; }

    /// <summary><c>ai.autofix.maxFiles</c>, within 1 to <see cref="HardMaxFiles"/>.</summary>
    public int MaxFiles { get; init; } = DefaultMaxFiles;

    /// <summary><c>ai.autofix.maxChangedLines</c> (added plus removed lines per run), within 1 to <see cref="HardMaxChangedLines"/>.</summary>
    public int MaxChangedLines { get; init; } = DefaultMaxChangedLines;

    /// <summary><c>ai.autofix.lineWindow</c>: lines either side of the finding's line that its patch may change, within 0 to <see cref="HardMaxLineWindow"/>.</summary>
    public int LineWindow { get; init; } = DefaultLineWindow;

    /// <summary><c>ai.autofix.ciFiles</c>: globs of files that run in CI. Null (unset, null or not a list) keeps the built-in list; an empty list turns the denial off.</summary>
    public IReadOnlyList<string>? CiFiles { get; init; }
}

/// <summary>AI code review plugin configuration.</summary>
public sealed record AIConfig
{
    public bool Enabled { get; init; }
    /// <summary>The provider that serves the call (<c>ai.provider</c>), lower-case. Default <c>azure-openai</c>.</summary>
    public string Provider { get; init; } = "azure-openai";
    /// <summary>The model name that applies when the policy names none (<c>gpt-4o</c>). A provider that needs an explicit model, such as <c>anthropic</c>, treats it as not set.</summary>
    public const string DefaultModel = "gpt-4o";
    /// <summary>The model or deployment name: <c>ai.model</c>, else <c>ai.deployment</c>, else <see cref="DefaultModel"/>.</summary>
    public string Deployment { get; init; } = DefaultModel;
    /// <summary>The model or deployment name; the same value as <see cref="Deployment"/>.</summary>
    public string Model => Deployment;
    /// <summary>Optional <c>ai.baseUrl</c> override. It must pass the endpoint guard: https, and no loopback, link-local or private address unless <see cref="AllowPrivateNetwork"/>.</summary>
    public string? BaseUrl { get; init; }
    /// <summary>When true, <see cref="BaseUrl"/> may name a loopback or private-network host (<c>ai.allowPrivateNetwork</c>). Link-local addresses stay refused. With <c>ollama</c> it also allows plain http for a loopback host.</summary>
    public bool AllowPrivateNetwork { get; init; }
    /// <summary>
    /// Host names that <see cref="BaseUrl"/> may name (<c>ai.allowedHosts</c>), exact names without scheme, port or path, compared without regard to case.
    /// <c>openai-compatible</c> needs the host of <c>ai.baseUrl</c> in this list; for <c>openai</c> and <c>azure-openai</c> a non-empty list is checked the same way.
    /// </summary>
    public IReadOnlyList<string> AllowedHosts { get; init; } = Array.Empty<string>();
    /// <summary>
    /// Providers that may serve the review (<c>ai.allowedProviders</c>), in canonical form (trimmed, lower-case). An empty list restricts nothing. The provider of the policy and
    /// of every <see cref="Fallback"/> entry must be in a non-empty list; otherwise that provider makes no call.
    /// </summary>
    public IReadOnlyList<string> AllowedProviders { get; init; } = Array.Empty<string>();
    /// <summary>
    /// Models that may serve the review (<c>ai.allowedModels</c>): exact names, or a name ending in one <c>*</c> that matches every model with that prefix, compared without regard to case.
    /// An empty list restricts nothing. The model of the policy and of every <see cref="Fallback"/> entry must match a non-empty list.
    /// </summary>
    public IReadOnlyList<string> AllowedModels { get; init; } = Array.Empty<string>();
    /// <summary>The entries of <c>ai.fallback</c> in order (at most <see cref="MaxFallbackEntries"/>). Each is tried only after the one before it fails with a timeout, HTTP 429, an HTTP 5xx status or a network failure.</summary>
    public IReadOnlyList<AiFallbackEntry> Fallback { get; init; } = Array.Empty<AiFallbackEntry>();
    /// <summary>The most <c>ai.fallback</c> entries that are read; further entries are ignored with a note.</summary>
    public const int MaxFallbackEntries = 3;
    /// <summary>
    /// The most one run may cost (<c>ai.maxCostPerRun</c>), in <see cref="CostCurrency"/>, priced with <see cref="CostPerMillionInputTokens"/> and <see cref="CostPerMillionOutputTokens"/>. A call is not made when its estimate
    /// (input tokens estimated from the prompt, plus <see cref="MaxTokens"/> at the output rate) would take the run over it. Null means no cap.
    /// </summary>
    public decimal? MaxCostPerRun { get; init; }
    /// <summary>
    /// The governance keys the policy sets with a value that cannot be read (<c>ai.allowedProviders</c>, <c>ai.allowedModels</c>, <c>ai.allowedHosts</c> that is not a list or has no usable entry;
    /// <c>ai.maxCostPerRun</c> that is not a number of at least 0). Names only, never the value. A policy that lists any makes no AI call: a restriction that cannot be read is not treated as no restriction.
    /// A key that is absent or null is unset and is not listed.
    /// </summary>
    public IReadOnlyList<string> GovernanceInvalid { get; init; } = Array.Empty<string>();
    /// <summary>
    /// How the reply is constrained (<c>ai.responseFormat</c>): <c>json-object</c> (the default), <c>json-schema</c> (the findings schema; one fall back to
    /// <c>json-object</c> when the provider answers HTTP 400) or <c>none</c> (the prompt only). See <see cref="AiResponseFormats"/>.
    /// </summary>
    public string ResponseFormat { get; init; } = AiResponseFormats.JsonObject;
    /// <summary>Seconds one provider call may take before it is cancelled (<c>ai.timeoutSeconds</c>, 1 to 600, default 60).</summary>
    public int TimeoutSeconds { get; init; } = 60;
    public int MaxTokens { get; init; } = 4096;
    public decimal CostBudgetPerRun { get; init; } = 0.10m;
    public string PromptVersion { get; init; } = "v1";
    /// <summary>The host drops AI findings with a confidence below this value (0 to 1). 0 keeps every finding. A finding without a confidence counts as 0.</summary>
    public double MinConfidence { get; init; }
    /// <summary>Price of one million input tokens, in <see cref="CostCurrency"/>. Null when the policy sets none; the audit then records no estimated cost.</summary>
    public decimal? CostPerMillionInputTokens { get; init; }
    /// <summary>Price of one million output tokens, in <see cref="CostCurrency"/>. Null when the policy sets none; the audit then records no estimated cost.</summary>
    public decimal? CostPerMillionOutputTokens { get; init; }
    /// <summary>Currency code that labels the two rates and the estimated cost. Default USD.</summary>
    public string CostCurrency { get; init; } = "USD";
    /// <summary>Tier 2: Optional repo-level system prompt override. When set, replaces the default EIP code-review prompt.</summary>
    public string? SystemPrompt { get; init; }
    /// <summary>Tier 2: Optional per-path system prompt overrides. Key = path prefix (e.g. apps/web), value = system prompt. Longest matching prefix wins.</summary>
    public IReadOnlyDictionary<string, string> SystemPromptOverrides { get; init; } = new Dictionary<string, string>();
    /// <summary>
    /// Reviewer notes per path glob (<c>ai.pathNotes</c>), in policy order. Only the notes whose glob matches a changed file go into the user message,
    /// within the limits of <see cref="AiPathNotes"/>. Entries without a path or a note are left out and reported by <see cref="PolicyLoader.GetAIConfigWarnings"/>.
    /// </summary>
    public IReadOnlyList<AiPathNote> PathNotes { get; init; } = Array.Empty<AiPathNote>();
}

/// <summary>One <c>ai.pathNotes</c> entry: a path glob (the syntax of <see cref="CustomRuleGlob"/>) and the reviewer note for the files it matches.</summary>
public sealed record AiPathNote(string Path, string Note);

/// <summary>Finding persistence configuration (Azure Blob Storage).</summary>
public sealed record PersistenceConfig
{
    public bool Enabled { get; init; }
    public string ContainerName { get; init; } = "eip-findings";
}

/// <summary>Review comments: <c>review.suggestions.enabled</c> lets the workflow post the fixes of findings as suggestions on the pull request. Off by default.</summary>
public sealed record ReviewSuggestionsConfig
{
    public bool Enabled { get; init; }
}

/// <summary>
/// The <c>report.annotations</c> key: the annotation budget. Code Scanning receives the findings at or above <see cref="MinSeverity"/> that name a file
/// (<see cref="AnnotationBudget"/>); the rest stay in <c>findings.json</c>, <c>report.md</c> and the pull request comment. The default is Minor.
/// </summary>
public sealed record ReportAnnotationsConfig
{
    /// <summary>The lowest severity that is annotated (<c>report.annotations.minSeverity</c>). Info, Minor, Major or Blocker; Minor when absent or not recognised.</summary>
    public Severity MinSeverity { get; init; } = AnnotationBudget.DefaultMinSeverity;

    /// <summary>Problems found while reading the key.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// The <c>report.sequenceDiagram</c> key: whether <c>report.md</c> carries the call view of the changed code, a Mermaid sequence diagram drawn from the parsed
/// source. It is display-only and never affects a finding or the gate, so it is on unless <c>enabled</c> is a recognised false spelling.
/// </summary>
public sealed record ReportSequenceDiagramConfig
{
    /// <summary><c>report.sequenceDiagram.enabled</c>; true when absent.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>The <c>report.reviewEffort</c> key: whether <c>run-summary.json</c> and the pull request comment carry the review effort estimate. On by default.</summary>
public sealed record ReportReviewEffortConfig
{
    public bool Enabled { get; init; } = true;
}

/// <summary>The <c>dashboard</c> section: what <c>dashboard-record.json</c> carries. <c>details</c> is on by default; off, the record has counts only.</summary>
public sealed record DashboardConfig
{
    /// <summary><c>dashboard.details</c>; true when absent.</summary>
    public bool Details { get; init; } = true;
}

/// <summary>The <c>report.walkthrough</c> key: whether <c>report.md</c>, and so the pull request comment, carries the walkthrough table of the changed files by area. On by default.</summary>
public sealed record ReportWalkthroughConfig
{
    /// <summary><c>report.walkthrough.enabled</c>; true when absent.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>The <c>report.relatedPullRequests</c> key: whether <c>report.md</c> lists the merged pull requests that recently touched the same files or modules. On by default.</summary>
public sealed record ReportRelatedPullRequestsConfig
{
    /// <summary><c>report.relatedPullRequests.enabled</c>; true when absent.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>The <c>report.preMergeChecks</c> key: whether <c>report.md</c>, and so the pull request comment, carries the collapsed "Pre-merge checks" table of the enabled <c>prHygiene</c> rules. On by default.</summary>
public sealed record ReportPreMergeChecksConfig
{
    /// <summary><c>report.preMergeChecks.enabled</c>; true when absent.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>
/// The <c>report.checkRuns</c> key: whether the repository asks for one GitHub check run per pre-merge check. Off by default. The Review Host only records the
/// value in <c>run-summary.json</c> as <c>PreMergeChecks.CheckRunsEnabled</c>; it creates no check run itself.
/// </summary>
public sealed record ReportCheckRunsConfig
{
    /// <summary><c>report.checkRuns.enabled</c>; false when absent.</summary>
    public bool Enabled { get; init; }
}

/// <summary>
/// The <c>report.mergeRisk</c> key: whether the run works out the merge risk, the level from Minimal to Critical for the reviewed commit. On by default. Off
/// leaves the line out of <c>report.md</c> and the pull request comment, writes <c>MergeRisk: null</c> to <c>run-summary.json</c> and
/// <c>dashboard-record.json</c>, and leaves the workflow outputs <c>merge-risk</c> and <c>merge-risk-sha</c> empty.
/// </summary>
public sealed record ReportMergeRiskConfig
{
    /// <summary><c>report.mergeRisk.enabled</c>; true when absent.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>The <c>report.securitySurface</c> key: whether the run rates the security surface of the change, for <c>report.md</c> and <c>run-summary.json</c>. On by default.</summary>
public sealed record ReportSecuritySurfaceConfig
{
    /// <summary><c>report.securitySurface.enabled</c>; true when absent.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>
/// The <c>report.changeType</c> key: whether <c>report.md</c>, and so the pull request comment, carries the change type line: the kind of change and, for a
/// bug fix, the severity of the issue it fixes, from fixed rules. On by default.
/// </summary>
public sealed record ReportChangeTypeConfig
{
    /// <summary><c>report.changeType.enabled</c>; true when absent.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>The <c>report.reviewDetails</c> key: whether <c>report.md</c>, and so the pull request comment, ends with the collapsed "Review details" block. On by default.</summary>
public sealed record ReportReviewDetailsConfig
{
    /// <summary><c>report.reviewDetails.enabled</c>; true when absent.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>The <c>report.sinceLastReview</c> key: whether <c>report.md</c>, and so the pull request comment, carries the "Since last review" block. On by default.</summary>
public sealed record ReportSinceLastReviewConfig
{
    /// <summary><c>report.sinceLastReview.enabled</c>; true when absent.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>The <c>report.agentPrompt</c> key: whether <c>report.md</c>, and so the pull request comment, carries the collapsed "Prompt for AI agents" block. On by default.</summary>
public sealed record ReportAgentPromptConfig
{
    /// <summary><c>report.agentPrompt.enabled</c>; true when absent.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>One forbidden crossing rule (path or layer).</summary>
public sealed record CrossRepoForbiddenCrossing(string? FromLayer, string? ToLayer, string? FromPrefix, string? ToPrefix);

/// <summary>Cross-repo and architecture drift configuration.</summary>
public sealed record CrossRepoConfig
{
    public bool Enabled { get; init; }
    public IReadOnlyList<CrossRepoForbiddenCrossing> ForbiddenCrossings { get; init; } = Array.Empty<CrossRepoForbiddenCrossing>();
}

/// <summary>Business context — work-item linkage (PR ↔ task references). Advisory by default.</summary>
public sealed record BusinessContextConfig
{
    public bool Enabled { get; init; }
    public bool WorkItemLinkCheckEnabled { get; init; } = true;
    /// <summary>When true and no work item ref found in PR title/body, emit advisory finding.</summary>
    public bool WorkItemRequireRef { get; init; }
    /// <summary>Reserved base URL for work item links (for example an Azure DevOps organisation and project). Read and validated, but no check or report uses it yet.</summary>
    public string? WorkItemBaseUrl { get; init; }
    /// <summary>When true, host fetches full work item context (title, description, parent, related, comments) via Azure DevOps API or MCP.</summary>
    public bool FetchFullContext { get; init; }
    /// <summary>Azure DevOps organization (e.g. myorg). Optional; can be set via EIP_AZURE_DEVOPS_ORG.</summary>
    public string? AzureDevOpsOrg { get; init; }
    /// <summary>Azure DevOps project (e.g. MyProject). Optional; can be set via EIP_AZURE_DEVOPS_PROJECT.</summary>
    public string? AzureDevOpsProject { get; init; }
}

/// <summary>Incident feedback — correlate changes with incident hotspots. Advisory by default.</summary>
public sealed record IncidentFeedbackConfig
{
    public bool Enabled { get; init; }
    /// <summary>Optional path or URL to incident/hotspot data. When empty, plugin emits no findings.</summary>
    public string? IncidentDataPath { get; init; }
}

/// <summary>
/// The path prefix lists of the policy (<c>testExpectation.watchPathPrefixes</c> and <c>testPathPrefixes</c>, <c>prRisk.criticalPathPrefixes</c> and
/// <c>warnIfDeletesUnderPaths</c>) as every check reads them: each prefix with the spaces at its ends trimmed, and blank entries left out, so
/// <c>"  src/security  "</c> is <c>src/security</c>. A prefix is a policy value, not a file name, so its spaces are not part of it.
/// </summary>
public static class PathPrefixes
{
    /// <summary>The prefixes, trimmed, without blank entries; null gives none.</summary>
    public static IReadOnlyList<string> Trimmed(IReadOnlyList<string>? prefixes) =>
        prefixes == null ? Array.Empty<string>() : prefixes.Select(p => (p ?? "").Trim()).Where(p => p.Length > 0).ToList();
}
