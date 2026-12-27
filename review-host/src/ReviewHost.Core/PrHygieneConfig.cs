using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>Safety limits and defaults of the <c>prHygiene</c> policy section. The policy can come from a pull request, so every value is bounded.</summary>
public static class PrHygieneLimits
{
    /// <summary>Default <c>prHygiene.title.minLength</c>, in characters of the trimmed title.</summary>
    public const int DefaultTitleMinLength = 10;
    /// <summary>Default <c>prHygiene.description.minLength</c>, in characters of the trimmed description without HTML comments.</summary>
    public const int DefaultDescriptionMinLength = 20;
    /// <summary>Largest accepted <c>minLength</c>. A larger value is reported and the default is used.</summary>
    public const int MaxMinLength = 2000;
    /// <summary>Most entries read from <c>prHygiene.description.requiredLines</c>. Later entries are ignored and reported.</summary>
    public const int MaxRequiredLines = 20;
    /// <summary>Longest accepted entry of <c>prHygiene.description.requiredLines</c>, in characters.</summary>
    public const int MaxRequiredLineLength = 200;
    /// <summary>Default <c>prHygiene.description.template.minSectionLength</c>: characters a required section needs beyond the template's example text.</summary>
    public const int DefaultMinSectionLength = 10;
    /// <summary>Most entries read from <c>prHygiene.description.template.placeholders</c>. Later entries are ignored and reported.</summary>
    public const int MaxPlaceholders = 20;
    /// <summary>Longest accepted entry of <c>prHygiene.description.template.placeholders</c>, in characters.</summary>
    public const int MaxPlaceholderLength = 200;
    /// <summary>Most entries read from <c>prHygiene.linkedWorkItem.patterns</c>. Later entries are ignored and reported.</summary>
    public const int MaxPatterns = 10;
    /// <summary>Most entries read from <c>prHygiene.linkedIssue.allowedRepositories</c>. Later entries are ignored and reported.</summary>
    public const int MaxAllowedRepositories = 20;
    /// <summary>Longest accepted <c>prHygiene.linkedIssue.requiredLabel</c>, in characters.</summary>
    public const int MaxRequiredLabelLength = 50;
    /// <summary>Most closing references whose issue is read in one run (the first ones by their place in the title and description); the rest are listed under Analysis limits as <c>cap-reached</c>.</summary>
    public const int MaxLinkedIssues = 5;
    /// <summary>The time limit, in seconds, of all the issue reads of one run together; a read still running at the limit is cancelled and listed as <c>timeout</c>.</summary>
    public const int LinkedIssueTimeLimitSeconds = 10;
    /// <summary>The most bytes read from one answer of the issues API (2 MB); a longer answer is not read and is listed as <c>api-unavailable</c>.</summary>
    public const int MaxIssueResponseBytes = 2 * 1024 * 1024;
    /// <summary>Most characters of the description that the scope check reads; the workflow and the action already pass no more (8,192).</summary>
    public const int MaxDescriptionChars = 8192;
    /// <summary>Default <c>prHygiene.scope.heading</c>: the level-2 heading of the description section that lists the affected areas.</summary>
    public const string DefaultScopeHeading = "Scope";
    /// <summary>Longest accepted <c>prHygiene.scope.heading</c>, in characters (the longest heading of a pull request template section).</summary>
    public const int MaxScopeHeadingLength = TemplatesLimits.MaxHeadingLength;
    /// <summary>Default <c>prHygiene.scope.maxFiles</c>: the most out-of-scope files reported one by one.</summary>
    public const int DefaultScopeMaxFiles = 10;
    /// <summary>Largest accepted <c>prHygiene.scope.maxFiles</c>. A larger value is reported and the default is used.</summary>
    public const int MaxScopeMaxFiles = 100;
    /// <summary>The globs of <c>prHygiene.scope.alwaysInScope</c> when the policy does not set it: Markdown files and the lock files of the package managers.</summary>
    public static readonly IReadOnlyList<string> DefaultAlwaysInScope = ["**/*.md", "**/packages.lock.json", "**/package-lock.json"];
    /// <summary>Most area names read from the description and the linked issues together; later names are ignored and listed under Analysis limits.</summary>
    public const int MaxDeclaredNames = 100;
    /// <summary>Most <c>PrHygiene-ScopeUnknownArea</c> findings of one run; the unknown names after them are counted under Analysis limits.</summary>
    public const int MaxUnknownAreaFindings = 10;
    /// <summary>Most changed paths the scope check compares with the areas; the paths after them are counted under Analysis limits.</summary>
    public const int MaxScopeFilesChecked = 5000;
    /// <summary>The time limit, in seconds, of the whole scope comparison; the files not reached are counted under Analysis limits.</summary>
    public const int ScopeTimeLimitSeconds = 5;
    /// <summary>Most characters kept from the "Affected areas" field of one issue.</summary>
    public const int MaxIssueAreasChars = 2000;
    /// <summary>Most entries read from <c>prHygiene.overrides.allowedUsers</c>. Later entries are ignored and reported.</summary>
    public const int MaxOverrideAllowedUsers = 20;
    /// <summary>The time limit, in seconds, of all the GitHub reads of the override step together; a read still running at the limit is cancelled and no override is applied.</summary>
    public const int OverrideTimeLimitSeconds = 30;
    /// <summary>Most lines kept from the "Affected areas" field of one issue.</summary>
    public const int MaxIssueAreasLines = 50;
    /// <summary>Default <c>prHygiene.docstrings.minCoverage</c>: the share of changed functions, in per cent, that must have a doc comment.</summary>
    public const int DefaultDocstringMinCoverage = 80;
    /// <summary>The globs of <c>prHygiene.docstrings.excludePaths</c> when the policy does not set it: test files and folders, whose functions rarely carry doc comments.</summary>
    public static readonly IReadOnlyList<string> DefaultDocstringExcludePaths =
        ["**/test/**", "**/tests/**", "**/__tests__/**", "**/*.Tests/**", "**/*.test.*", "**/*.spec.*", "**/test_*.py", "**/*_test.py", "**/*Tests.cs", "**/*Test.java"];
    /// <summary>Most changed files the docstring check parses; the files after them are counted under Analysis limits.</summary>
    public const int MaxDocstringFiles = 200;
    /// <summary>Most functions without a doc comment that the finding names; the rest are counted in its message.</summary>
    public const int MaxDocstringFunctionsNamed = 10;
}

/// <summary>
/// How a <c>prHygiene</c> rule that runs treats its findings. The policy key <c>prHygiene.&lt;rule&gt;.mode</c> takes <c>off</c>, <c>warning</c> or <c>error</c>;
/// <c>off</c> is a rule whose <c>Enabled</c> is false. A rule without <c>mode</c> keeps the older keys: <c>enabled: true</c> gives <see cref="BySeverity"/>.
/// </summary>
public enum PrCheckMode
{
    /// <summary>No <c>mode</c> key: the findings gate by their severity against <c>gate.failThreshold</c>, like other deterministic findings.</summary>
    BySeverity,
    /// <summary><c>mode: warning</c>: the findings are advisory (<see cref="Finding.Advisory"/>) and never block a merge.</summary>
    Warning,
    /// <summary><c>mode: error</c>: the findings block a gating run at any severity (<see cref="Finding.BlocksAtAnySeverity"/>).</summary>
    Error
}

/// <summary>The <c>prHygiene.title</c> rule: a minimum length and an optional regular expression for the pull request title.</summary>
public sealed record PrTitleRule
{
    /// <summary>True when the rule runs: <c>prHygiene.title.mode</c> is <c>warning</c> or <c>error</c>, or, without <c>mode</c>, <c>prHygiene.title.enabled</c> is true. Off by default.</summary>
    public bool Enabled { get; init; }
    /// <summary>How the findings of the rule gate when it runs (<c>prHygiene.title.mode</c>). <see cref="PrCheckMode.BySeverity"/> without <c>mode</c>.</summary>
    public PrCheckMode Mode { get; init; } = PrCheckMode.BySeverity;
    /// <summary><c>prHygiene.title.minLength</c>: the trimmed title must have at least this many characters. 0 checks no length.</summary>
    public int MinLength { get; init; } = PrHygieneLimits.DefaultTitleMinLength;
    /// <summary><c>prHygiene.title.pattern</c>, compiled with <see cref="CustomRuleLimits.MatchTimeout"/>; null when not set or not valid.</summary>
    public Regex? Pattern { get; init; }
    /// <summary><c>prHygiene.title.severity</c>. Minor by default.</summary>
    public Severity Severity { get; init; } = Severity.Minor;
}

/// <summary>
/// The <c>prHygiene.description.template</c> key: judge the description by the sections of the effective pull request template (the <c>templates</c> policy
/// section). A required section whose heading is missing is a missing required line; one that is empty, or holds only the template's example text, is a finding.
/// </summary>
public sealed record PrDescriptionTemplateRule
{
    /// <summary><c>prHygiene.description.template.enabled</c>: take the required sections from the effective template. Off by default.</summary>
    public bool Enabled { get; init; }
    /// <summary><c>prHygiene.description.template.minSectionLength</c>: characters a section that keeps the template's example text must add to it (0 to 2000).</summary>
    public int MinSectionLength { get; init; } = PrHygieneLimits.DefaultMinSectionLength;
    /// <summary><c>prHygiene.description.template.placeholders</c>: extra texts that count as example text when they are all a section holds, for example <c>TBD</c>.</summary>
    public IReadOnlyList<string> Placeholders { get; init; } = Array.Empty<string>();
}

/// <summary>The <c>prHygiene.description</c> rule: a non-empty description of a minimum length that holds the required lines and, with <see cref="Template"/>, the required sections.</summary>
public sealed record PrDescriptionRule
{
    /// <summary>True when the rule runs: <c>prHygiene.description.mode</c> is <c>warning</c> or <c>error</c>, or, without <c>mode</c>, <c>prHygiene.description.enabled</c> is true. Off by default.</summary>
    public bool Enabled { get; init; }
    /// <summary>How the findings of the rule gate when it runs (<c>prHygiene.description.mode</c>). <see cref="PrCheckMode.BySeverity"/> without <c>mode</c>.</summary>
    public PrCheckMode Mode { get; init; } = PrCheckMode.BySeverity;
    /// <summary><c>prHygiene.description.minLength</c>: characters of the trimmed description without HTML comments. 0 checks only that it is not empty.</summary>
    public int MinLength { get; init; } = PrHygieneLimits.DefaultDescriptionMinLength;
    /// <summary><c>prHygiene.description.requiredLines</c>: headings or checkbox lines the description must hold.</summary>
    public IReadOnlyList<string> RequiredLines { get; init; } = Array.Empty<string>();
    /// <summary><c>prHygiene.description.template</c>: the required sections of the effective pull request template.</summary>
    public PrDescriptionTemplateRule Template { get; init; } = new();
    /// <summary><c>prHygiene.description.severity</c>. Minor by default.</summary>
    public Severity Severity { get; init; } = Severity.Minor;
}

/// <summary>The <c>prHygiene.linkedWorkItem</c> rule: the pull request title or description references an issue or work item.</summary>
public sealed record PrLinkedWorkItemRule
{
    /// <summary>True when the rule runs: <c>prHygiene.linkedWorkItem.mode</c> is <c>warning</c> or <c>error</c>, or, without <c>mode</c>, <c>prHygiene.linkedWorkItem.enabled</c> is true. Off by default.</summary>
    public bool Enabled { get; init; }
    /// <summary>How the findings of the rule gate when it runs (<c>prHygiene.linkedWorkItem.mode</c>). <see cref="PrCheckMode.BySeverity"/> without <c>mode</c>.</summary>
    public PrCheckMode Mode { get; init; } = PrCheckMode.BySeverity;
    /// <summary><c>prHygiene.linkedWorkItem.patterns</c>, compiled with <see cref="CustomRuleLimits.MatchTimeout"/>: more reference forms beside the built-in ones.</summary>
    public IReadOnlyList<Regex> Patterns { get; init; } = Array.Empty<Regex>();
    /// <summary><c>prHygiene.linkedWorkItem.severity</c>. Minor by default.</summary>
    public Severity Severity { get; init; } = Severity.Minor;
}

/// <summary>
/// The <c>prHygiene.linkedIssue</c> rule: each GitHub issue that the pull request closes (<c>Closes #123</c>) exists, is open (or closed as completed when allowed),
/// is in this repository or an allowed one, and carries the required label. The host reads the issues; the rule judges what it read.
/// </summary>
public sealed record PrLinkedIssueRule
{
    /// <summary>True when the rule runs: <c>prHygiene.linkedIssue.mode</c> is <c>warning</c> or <c>error</c>, or, without <c>mode</c>, <c>prHygiene.linkedIssue.enabled</c> is true. Off by default.</summary>
    public bool Enabled { get; init; }
    /// <summary>How the findings of the rule gate when it runs (<c>prHygiene.linkedIssue.mode</c>). <see cref="PrCheckMode.BySeverity"/> without <c>mode</c>.</summary>
    public PrCheckMode Mode { get; init; } = PrCheckMode.BySeverity;
    /// <summary><c>prHygiene.linkedIssue.allowedRepositories</c>: more repositories, as <c>&lt;org&gt;/&lt;repo&gt;</c>, whose issues count. This repository always counts.</summary>
    public IReadOnlyList<string> AllowedRepositories { get; init; } = Array.Empty<string>();
    /// <summary><c>prHygiene.linkedIssue.requiredLabel</c>: a label every linked issue must carry, matched without regard to case; null checks no label.</summary>
    public string? RequiredLabel { get; init; }
    /// <summary><c>prHygiene.linkedIssue.allowClosedCompleted</c>: true lets an issue closed as completed pass. Default false.</summary>
    public bool AllowClosedCompleted { get; init; }
    /// <summary><c>prHygiene.linkedIssue.requireClosingReference</c>: true makes a pull request that closes no issue a finding. Default true.</summary>
    public bool RequireClosingReference { get; init; } = true;
    /// <summary><c>prHygiene.linkedIssue.severity</c>. Minor by default.</summary>
    public Severity Severity { get; init; } = Severity.Minor;

    /// <summary>True when issues of <paramref name="repository"/> (<c>&lt;org&gt;/&lt;repo&gt;</c>) count: it is <paramref name="thisRepository"/> or in <see cref="AllowedRepositories"/>. Case is ignored.</summary>
    public bool IsAllowedRepository(string repository, string? thisRepository) =>
        string.Equals(repository, thisRepository, StringComparison.OrdinalIgnoreCase)
        || AllowedRepositories.Any(r => string.Equals(r, repository, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The <c>prHygiene.scope</c> rule: the changed files lie inside the areas that the pull request declares. The declared areas are the names under the
/// description's <see cref="Heading"/> section and in the "Affected areas" field of the linked issues; each name maps to path globs through
/// <c>templates.areas</c>. The check uses no AI and no guess: a name that is not in the map is reported, never matched loosely.
/// </summary>
public sealed record PrScopeRule
{
    /// <summary>True when the rule runs: <c>prHygiene.scope.mode</c> is <c>warning</c> or <c>error</c>, or, without <c>mode</c>, <c>prHygiene.scope.enabled</c> is true. Off by default.</summary>
    public bool Enabled { get; init; }
    /// <summary>How the findings of the rule gate when it runs (<c>prHygiene.scope.mode</c>). <see cref="PrCheckMode.BySeverity"/> without <c>mode</c>.</summary>
    public PrCheckMode Mode { get; init; } = PrCheckMode.BySeverity;
    /// <summary><c>prHygiene.scope.heading</c>: the level-2 heading of the description section that lists the areas. <c>Scope</c> by default.</summary>
    public string Heading { get; init; } = PrHygieneLimits.DefaultScopeHeading;
    /// <summary><c>prHygiene.scope.sources</c> contains <c>description</c>: take area names from the description's section. Default true.</summary>
    public bool UseDescription { get; init; } = true;
    /// <summary><c>prHygiene.scope.sources</c> contains <c>linkedIssue</c>: take area names from the "Affected areas" field of each linked issue. Default true.</summary>
    public bool UseLinkedIssue { get; init; } = true;
    /// <summary><c>prHygiene.scope.alwaysInScope</c>: path globs of files that are in scope whatever areas are declared.</summary>
    public IReadOnlyList<string> AlwaysInScope { get; init; } = PrHygieneLimits.DefaultAlwaysInScope;
    /// <summary><c>prHygiene.scope.requireDeclared</c>: true makes a pull request that declares no area a finding. Default false.</summary>
    public bool RequireDeclared { get; init; }
    /// <summary><c>prHygiene.scope.maxFiles</c>: the most out-of-scope files reported one by one (1 to 100). The rest are counted under Analysis limits.</summary>
    public int MaxFiles { get; init; } = PrHygieneLimits.DefaultScopeMaxFiles;
    /// <summary><c>prHygiene.scope.severity</c>. Minor by default.</summary>
    public Severity Severity { get; init; } = Severity.Minor;
}

/// <summary>
/// The <c>prHygiene.docstrings</c> rule: enough of the changed functions have a doc comment. A changed function is a named function or method of a C#, TypeScript,
/// JavaScript, Python or Java file with at least one added line; the coverage is the share of them with a doc comment. Read from the parsed source, with no AI.
/// </summary>
public sealed record PrDocstringsRule
{
    /// <summary>True when the rule runs: <c>prHygiene.docstrings.mode</c> is <c>warning</c> or <c>error</c>, or, without <c>mode</c>, <c>prHygiene.docstrings.enabled</c> is true. Off by default.</summary>
    public bool Enabled { get; init; }
    /// <summary>How the finding of the rule gates when it runs (<c>prHygiene.docstrings.mode</c>). <see cref="PrCheckMode.BySeverity"/> without <c>mode</c>.</summary>
    public PrCheckMode Mode { get; init; } = PrCheckMode.BySeverity;
    /// <summary><c>prHygiene.docstrings.minCoverage</c>: the share of changed functions, in per cent from 0 to 100, that must have a doc comment.</summary>
    public int MinCoverage { get; init; } = PrHygieneLimits.DefaultDocstringMinCoverage;
    /// <summary><c>prHygiene.docstrings.excludePaths</c>: path globs of files whose functions are not counted. Test files by default.</summary>
    public IReadOnlyList<string> ExcludePaths { get; init; } = PrHygieneLimits.DefaultDocstringExcludePaths;
    /// <summary><c>prHygiene.docstrings.severity</c>. Minor by default.</summary>
    public Severity Severity { get; init; } = Severity.Minor;
}

/// <summary>
/// The <c>prHygiene.overrides</c> key: whether a person may tell EIP, with <c>/eip override</c>, to treat one pre-merge check as passed for one pull request on one
/// commit, which checks that applies to, and which logins may do it besides the approvers of the commit and the code owners of the changed files.
/// Off by default. The policy is read at the base commit, so a pull request cannot switch it on for itself.
/// </summary>
public sealed record PrOverridesRule
{
    /// <summary><c>prHygiene.overrides.enabled</c>: allow <c>/eip override</c> for this repository. Default false.</summary>
    public bool Enabled { get; init; }
    /// <summary>
    /// <c>prHygiene.overrides.checks</c>: the check ids (<see cref="PreMergeCheckCodes"/>) that can be overridden, in canonical form. An empty list allows none. Only the five
    /// pre-merge check ids can appear: no other check, and no secret, Blocker or policy lock finding, has an id that can be listed.
    /// </summary>
    public IReadOnlyList<string> Checks { get; init; } = Array.Empty<string>();
    /// <summary><c>prHygiene.overrides.allowedUsers</c>: GitHub logins that may override besides approvers and code owners, at most <see cref="PrHygieneLimits.MaxOverrideAllowedUsers"/>.</summary>
    public IReadOnlyList<string> AllowedUsers { get; init; } = Array.Empty<string>();
}

/// <summary>The <c>prHygiene</c> policy section: rules about the pull request itself. Every rule is off by default.</summary>
public sealed record PrHygieneConfig
{
    public PrTitleRule Title { get; init; } = new();
    public PrDescriptionRule Description { get; init; } = new();
    public PrLinkedWorkItemRule LinkedWorkItem { get; init; } = new();
    public PrLinkedIssueRule LinkedIssue { get; init; } = new();
    public PrScopeRule Scope { get; init; } = new();
    /// <summary>The docstring coverage of the changed functions (<c>prHygiene.docstrings</c>).</summary>
    public PrDocstringsRule Docstrings { get; init; } = new();
    /// <summary>The one-pull-request override of a check (<c>prHygiene.overrides</c>). Off by default.</summary>
    public PrOverridesRule Overrides { get; init; } = new();

    /// <summary>Problems found while reading the section; each becomes an Info <c>EIP-Config</c> finding.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>The policy keys of the rules in <c>error</c> mode (for example <c>prHygiene.title</c>), in the order title, description, linked work item, linked issue, scope, docstrings. Their findings block a gating run at any severity.</summary>
    public IReadOnlyList<string> ErrorModeRuleKeys =>
        new (bool Error, string Key)[]
        {
            (Title.Enabled && Title.Mode == PrCheckMode.Error, "prHygiene.title"),
            (Description.Enabled && Description.Mode == PrCheckMode.Error, "prHygiene.description"),
            (LinkedWorkItem.Enabled && LinkedWorkItem.Mode == PrCheckMode.Error, "prHygiene.linkedWorkItem"),
            (LinkedIssue.Enabled && LinkedIssue.Mode == PrCheckMode.Error, "prHygiene.linkedIssue"),
            (Scope.Enabled && Scope.Mode == PrCheckMode.Error, "prHygiene.scope"),
            (Docstrings.Enabled && Docstrings.Mode == PrCheckMode.Error, "prHygiene.docstrings")
        }.Where(r => r.Error).Select(r => r.Key).ToArray();

    /// <summary>True when at least one rule is on.</summary>
    public bool AnyEnabled => Title.Enabled || Description.Enabled || LinkedWorkItem.Enabled || LinkedIssue.Enabled || Scope.Enabled || Docstrings.Enabled;
}
