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

/// <summary>The <c>prHygiene.title</c> rule: a minimum length and an optional regular expression for the pull request title.</summary>
public sealed record PrTitleRule
{
    /// <summary><c>prHygiene.title.enabled</c>. Off by default.</summary>
    public bool Enabled { get; init; }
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
    /// <summary><c>prHygiene.description.enabled</c>. Off by default.</summary>
    public bool Enabled { get; init; }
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
    /// <summary><c>prHygiene.linkedWorkItem.enabled</c>. Off by default.</summary>
    public bool Enabled { get; init; }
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

    /// <summary>True when at least one rule is on.</summary>
    public bool AnyEnabled => Title.Enabled || Description.Enabled || LinkedWorkItem.Enabled;
}
