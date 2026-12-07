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
    /// <summary>Most entries read from <c>prHygiene.linkedWorkItem.patterns</c>. Later entries are ignored and reported.</summary>
    public const int MaxPatterns = 10;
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

/// <summary>The <c>prHygiene.description</c> rule: a non-empty description of a minimum length that holds the required lines.</summary>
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

/// <summary>The <c>prHygiene</c> policy section: rules about the pull request itself. Every rule is off by default.</summary>
public sealed record PrHygieneConfig
{
    public PrTitleRule Title { get; init; } = new();
    public PrDescriptionRule Description { get; init; } = new();
    public PrLinkedWorkItemRule LinkedWorkItem { get; init; } = new();

    /// <summary>Problems found while reading the section; each becomes an Info <c>EIP-Config</c> finding.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>The policy keys of the rules in <c>error</c> mode (for example <c>prHygiene.title</c>), in the order title, description, linked work item. Their findings block a gating run at any severity.</summary>
    public IReadOnlyList<string> ErrorModeRuleKeys =>
        new (bool Error, string Key)[]
        {
            (Title.Enabled && Title.Mode == PrCheckMode.Error, "prHygiene.title"),
            (Description.Enabled && Description.Mode == PrCheckMode.Error, "prHygiene.description"),
            (LinkedWorkItem.Enabled && LinkedWorkItem.Mode == PrCheckMode.Error, "prHygiene.linkedWorkItem")
        }.Where(r => r.Error).Select(r => r.Key).ToArray();

    /// <summary>True when at least one rule is on.</summary>
    public bool AnyEnabled => Title.Enabled || Description.Enabled || LinkedWorkItem.Enabled;
}
