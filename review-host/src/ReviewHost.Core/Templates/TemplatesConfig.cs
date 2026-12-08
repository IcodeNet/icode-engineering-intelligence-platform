namespace ReviewHost.Core;

/// <summary>Safety limits and defaults of the <c>templates</c> policy section. The policy can come from a pull request, so every value is bounded.</summary>
public static class TemplatesLimits
{
    /// <summary>Default <c>templates.pullRequest.path</c>: where GitHub reads the pull request template.</summary>
    public const string DefaultPullRequestPath = ".github/pull_request_template.md";
    /// <summary>Default <c>templates.issueForms.directory</c>: where GitHub reads issue forms.</summary>
    public const string DefaultIssueFormsDirectory = ".github/ISSUE_TEMPLATE";
    /// <summary>Longest accepted path, in characters.</summary>
    public const int MaxPathLength = 200;
    /// <summary>Most entries read from <c>templates.pullRequest.sections</c>. Later entries are ignored and reported.</summary>
    public const int MaxSections = 20;
    /// <summary>Longest accepted section heading, in characters.</summary>
    public const int MaxHeadingLength = 80;
    /// <summary>Longest accepted section hint or placeholder, in characters.</summary>
    public const int MaxHintLength = 300;
    /// <summary>Most checkboxes of one section. Later entries are ignored and reported.</summary>
    public const int MaxCheckboxes = 20;
    /// <summary>Longest accepted checkbox text, in characters.</summary>
    public const int MaxCheckboxLength = 200;
    /// <summary>Most areas read from <c>templates.areas</c>. Later entries are ignored and reported.</summary>
    public const int MaxAreas = 50;
    /// <summary>Most globs of one area. An area with more is ignored and reported.</summary>
    public const int MaxGlobsPerArea = 20;
    /// <summary>Longest accepted area name, in characters.</summary>
    public const int MaxAreaNameLength = 40;
    /// <summary>Most bytes read from a file at the base commit (512 KB); a larger file is not read.</summary>
    public const int MaxBaseFileBytes = 512 * 1024;
}

/// <summary>Where the pull request template is defined: <c>templates.pullRequest.source</c>.</summary>
public enum TemplateSource
{
    /// <summary><c>policy</c> (the default): EIP writes the file from the keys of the <c>templates</c> section.</summary>
    Policy,
    /// <summary><c>repo-file</c>: the repository's own file is the definition. EIP never writes it and reads it at the base commit.</summary>
    RepoFile
}

/// <summary>One section of the pull request template: a level-2 heading and what goes under it.</summary>
public sealed record TemplateSection
{
    /// <summary>The heading text, without the <c>## </c> in front.</summary>
    public required string Heading { get; init; }
    /// <summary>True when a pull request description must fill the section in. Default true.</summary>
    public bool Required { get; init; } = true;
    /// <summary>Guidance written as an HTML comment, so it never counts as text of the description. Null for none.</summary>
    public string? Hint { get; init; }
    /// <summary>Example text written under the heading. A section left with only this text counts as not filled in. Null for none.</summary>
    public string? Placeholder { get; init; }
    /// <summary>Checkbox lines written under the heading, unticked.</summary>
    public IReadOnlyList<string> Checkboxes { get; init; } = Array.Empty<string>();
}

/// <summary>The <c>templates.pullRequest</c> key after validation.</summary>
public sealed record PullRequestTemplateConfig
{
    /// <summary><c>templates.pullRequest.source</c>. <see cref="TemplateSource.Policy"/> by default.</summary>
    public TemplateSource Source { get; init; } = TemplateSource.Policy;
    /// <summary><c>templates.pullRequest.path</c>, relative to the repository root; null when the policy value was refused, so the template is neither written nor read.</summary>
    public string? Path { get; init; } = TemplatesLimits.DefaultPullRequestPath;
    /// <summary>The sections, in order. Ignored when <see cref="Source"/> is <see cref="TemplateSource.RepoFile"/>.</summary>
    public IReadOnlyList<TemplateSection> Sections { get; init; } = TemplatesDefaults.Sections;
}

/// <summary>The <c>templates.issueForms</c> key after validation.</summary>
public sealed record IssueFormsConfig
{
    /// <summary><c>templates.issueForms.enabled</c>: write the issue forms. Off by default.</summary>
    public bool Enabled { get; init; }
    /// <summary><c>templates.issueForms.directory</c>, relative to the repository root; null when the policy value was refused, so no form is written.</summary>
    public string? Directory { get; init; } = TemplatesLimits.DefaultIssueFormsDirectory;
    /// <summary>The built-in forms to write, in the order of <see cref="TemplatesDefaults.FormNames"/>.</summary>
    public IReadOnlyList<string> Forms { get; init; } = TemplatesDefaults.FormNames;
}

/// <summary>One entry of <c>templates.areas</c>: an area name and the path globs of the files that belong to it.</summary>
public sealed record TemplateArea(string Name, IReadOnlyList<string> Globs);

/// <summary>The <c>templates</c> section after validation. <see cref="Warnings"/> become Info <c>EIP-Config</c> findings.</summary>
public sealed record TemplatesConfig
{
    /// <summary>True when the effective policy has a <c>templates</c> section.</summary>
    public bool Defined { get; init; }
    /// <summary>The pull request template.</summary>
    public PullRequestTemplateConfig PullRequest { get; init; } = new();
    /// <summary>The issue forms.</summary>
    public IssueFormsConfig IssueForms { get; init; } = new();
    /// <summary>The areas, in the order of the policy, shared by the issue forms' "Affected areas" field and the scope check.</summary>
    public IReadOnlyList<TemplateArea> Areas { get; init; } = Array.Empty<TemplateArea>();
    /// <summary>Values that could not be used, as configuration notes.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>The built-in values of the <c>templates</c> section.</summary>
public static class TemplatesDefaults
{
    /// <summary>The names of the built-in issue forms, in the order they are written: <c>bug</c>, <c>feature</c> and <c>chore</c>.</summary>
    public static IReadOnlyList<string> FormNames { get; } = ["bug", "feature", "chore"];

    /// <summary>The sections used when no layer sets <c>templates.pullRequest.sections</c>.</summary>
    public static IReadOnlyList<TemplateSection> Sections { get; } =
    [
        new TemplateSection { Heading = "Summary", Required = true, Hint = "What does the change do, and why?" },
        new TemplateSection { Heading = "Scope", Required = true, Hint = "Name the affected areas, one per line. The areas are listed under templates.areas in the EIP policy." },
        new TemplateSection { Heading = "Testing", Required = true, Placeholder = "Describe how you tested the change." },
        new TemplateSection { Heading = "Checklist", Required = false, Checkboxes = ["No secrets or personal data in the diff"] }
    ];
}
