using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>Whether the effective pull request template could be worked out, and if not, why.</summary>
public enum EffectiveTemplateStatus
{
    /// <summary>The sections are known: from the policy, or from the repository's file at the base commit.</summary>
    Ready,
    /// <summary>The policy path was refused (see <see cref="TemplatePaths.Check"/>), so no file is read.</summary>
    PathRefused,
    /// <summary>The base commit is not in the checkout: the reason code <c>base-unavailable</c>.</summary>
    BaseUnavailable,
    /// <summary><c>source: repo-file</c>, and the base commit has no file at the path.</summary>
    FileMissing,
    /// <summary><c>source: repo-file</c>, and the file is larger than <see cref="TemplatesLimits.MaxBaseFileBytes"/>.</summary>
    FileTooLarge
}

/// <summary>The pull request template that the checks judge a description by, and where it came from.</summary>
public sealed record EffectivePullRequestTemplate
{
    /// <summary>Whether the sections are known.</summary>
    public required EffectiveTemplateStatus Status { get; init; }
    /// <summary>Where the template is defined.</summary>
    public TemplateSource Source { get; init; }
    /// <summary>The template path, relative to the repository root; null when it was refused.</summary>
    public string? Path { get; init; }
    /// <summary>The sections, in order. Empty unless <see cref="Status"/> is <see cref="EffectiveTemplateStatus.Ready"/>.</summary>
    public IReadOnlyList<TemplateSection> Sections { get; init; } = Array.Empty<TemplateSection>();
}

/// <summary>Works out the effective pull request template from the <c>templates</c> policy section.</summary>
public static class EffectiveTemplate
{
    /// <summary>
    /// With <c>source: policy</c> the sections are the policy's. With <c>source: repo-file</c> the repository's file is read at the base commit through
    /// <paramref name="reader"/> (null means no base commit is available) and parsed by <see cref="RepoFileTemplateParser.Parse"/>, so a pull request is judged
    /// by the template it started from, never by a template it changes.
    /// </summary>
    public static EffectivePullRequestTemplate Resolve(TemplatesConfig config, IBaseCommitReader? reader)
    {
        var pr = config.PullRequest;
        if (pr.Path == null)
            return new EffectivePullRequestTemplate { Status = EffectiveTemplateStatus.PathRefused, Source = pr.Source };
        if (pr.Source == TemplateSource.Policy)
            return new EffectivePullRequestTemplate { Status = EffectiveTemplateStatus.Ready, Source = pr.Source, Path = pr.Path, Sections = pr.Sections };
        if (reader == null)
            return new EffectivePullRequestTemplate { Status = EffectiveTemplateStatus.BaseUnavailable, Source = pr.Source, Path = pr.Path };

        var result = reader.Read(pr.Path);
        var status = result.Status switch
        {
            BaseFileStatus.Read => EffectiveTemplateStatus.Ready,
            BaseFileStatus.NotFound => EffectiveTemplateStatus.FileMissing,
            BaseFileStatus.TooLarge => EffectiveTemplateStatus.FileTooLarge,
            BaseFileStatus.Refused => EffectiveTemplateStatus.PathRefused,
            _ => EffectiveTemplateStatus.BaseUnavailable
        };
        return new EffectivePullRequestTemplate
        {
            Status = status,
            Source = pr.Source,
            Path = pr.Path,
            Sections = status == EffectiveTemplateStatus.Ready ? RepoFileTemplateParser.Parse(result.Content ?? "") : Array.Empty<TemplateSection>()
        };
    }
}

/// <summary>
/// Reads the sections of a repository's own pull request template (<c>source: repo-file</c>). Every level-2 heading (<c>## ...</c>) outside a code fence starts
/// a section. The section is required unless the first non-blank line after the heading is <c>&lt;!-- eip: optional --&gt;</c>. HTML comments are its hint and
/// never its text; unticked checkbox lines (<c>- [ ] ...</c>) are its checkboxes; the remaining text, trimmed, is its placeholder. A level-1 heading ends the
/// section before it; deeper headings belong to it. At most <see cref="TemplatesLimits.MaxSections"/> sections are read, and a heading longer than
/// <see cref="TemplatesLimits.MaxHeadingLength"/> characters or repeated is skipped.
/// </summary>
public static class RepoFileTemplateParser
{
    private static readonly Regex OptionalMark = new(@"^<!--\s*eip:\s*optional\s*-->$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Checkbox = new(@"^[-*] \[ \] (.+)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The sections of <paramref name="markdown"/>, in order.</summary>
    public static IReadOnlyList<TemplateSection> Parse(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sections = new List<TemplateSection>();
        var headings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? heading = null;
        var body = new List<string>();
        var inFence = false;

        void Flush()
        {
            if (heading != null && sections.Count < TemplatesLimits.MaxSections && heading.Length <= TemplatesLimits.MaxHeadingLength && headings.Add(heading))
                sections.Add(BuildSection(heading, body));
            heading = null;
            body.Clear();
        }

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                inFence = !inFence;
            if (!inFence && line.StartsWith("## ", StringComparison.Ordinal))
            {
                Flush();
                heading = TextNormaliser.StripUnsafeCharacters(line[3..]).Trim().TrimEnd('#').Trim();
                if (heading.Length == 0)
                    heading = null;
                continue;
            }
            if (!inFence && line.StartsWith("# ", StringComparison.Ordinal))
            {
                Flush();
                continue;
            }
            if (heading != null)
                body.Add(line);
        }
        Flush();
        return sections;
    }

    private static TemplateSection BuildSection(string heading, List<string> body)
    {
        var firstText = body.FirstOrDefault(l => l.Trim().Length > 0)?.Trim();
        var required = firstText == null || !IsMatch(OptionalMark, firstText);
        var text = TextNormaliser.StripHtmlComments(string.Join("\n", body));
        var checkboxes = new List<string>();
        var rest = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var match = Checkbox.Match(line.Trim());
            if (match.Success)
                checkboxes.Add(match.Groups[1].Value.Trim());
            else
                rest.Add(line);
        }
        var placeholder = string.Join("\n", rest).Trim();
        return new TemplateSection
        {
            Heading = heading,
            Required = required,
            Placeholder = placeholder.Length == 0 ? null : placeholder,
            Checkboxes = checkboxes
        };
    }

    private static bool IsMatch(Regex regex, string text)
    {
        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}

/// <summary>The configuration notes about the effective pull request template.</summary>
public static class TemplateNotes
{
    /// <summary>
    /// The note for a repository's own template (<c>source: repo-file</c>) that cannot be used: the base commit has no file at the path, or the file is too large.
    /// Null when the template is ready, when the path was refused (the policy loader already reported it) and when the base commit is not available (an Analysis
    /// limits entry belongs to the checks that read the template).
    /// </summary>
    public static string? ForRepoFile(EffectivePullRequestTemplate template) => template.Status switch
    {
        EffectiveTemplateStatus.FileMissing =>
            $"templates.pullRequest.source is repo-file, but the base commit has no file at {template.Path}; there is no pull request template to judge descriptions by. Add the file, or set source: policy so that EIP writes it",
        EffectiveTemplateStatus.FileTooLarge =>
            $"templates.pullRequest.source is repo-file, but the file {template.Path} at the base commit is larger than {TemplatesLimits.MaxBaseFileBytes / 1024} KB, so it was not read",
        _ => null
    };
}
