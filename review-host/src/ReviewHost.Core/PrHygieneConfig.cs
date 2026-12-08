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

/// <summary>The <c>prHygiene</c> policy section: rules about the pull request itself. Every rule is off by default.</summary>
public sealed record PrHygieneConfig
{
    public PrTitleRule Title { get; init; } = new();
    public PrDescriptionRule Description { get; init; } = new();
    public PrLinkedWorkItemRule LinkedWorkItem { get; init; } = new();
    public PrLinkedIssueRule LinkedIssue { get; init; } = new();

    /// <summary>Problems found while reading the section; each becomes an Info <c>EIP-Config</c> finding.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>The policy keys of the rules in <c>error</c> mode (for example <c>prHygiene.title</c>), in the order title, description, linked work item, linked issue. Their findings block a gating run at any severity.</summary>
    public IReadOnlyList<string> ErrorModeRuleKeys =>
        new (bool Error, string Key)[]
        {
            (Title.Enabled && Title.Mode == PrCheckMode.Error, "prHygiene.title"),
            (Description.Enabled && Description.Mode == PrCheckMode.Error, "prHygiene.description"),
            (LinkedWorkItem.Enabled && LinkedWorkItem.Mode == PrCheckMode.Error, "prHygiene.linkedWorkItem"),
            (LinkedIssue.Enabled && LinkedIssue.Mode == PrCheckMode.Error, "prHygiene.linkedIssue")
        }.Where(r => r.Error).Select(r => r.Key).ToArray();

    /// <summary>True when at least one rule is on.</summary>
    public bool AnyEnabled => Title.Enabled || Description.Enabled || LinkedWorkItem.Enabled || LinkedIssue.Enabled;
}
