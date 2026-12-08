using System.Text;

namespace ReviewHost.Core;

/// <summary>One file that <see cref="TemplateRenderer"/> writes: its path relative to the repository root and its content.</summary>
public sealed record RenderedTemplateFile(string Path, string Content);

/// <summary>
/// Writes the pull request template and the issue forms from the <c>templates</c> policy section. The output depends only on the policy: the same policy
/// always gives the same bytes (line feeds, UTF-8, one line feed at the end), so a file in a repository can be compared with its rendering. Every file starts
/// with a comment that says EIP wrote it. The issue forms are GitHub issue forms: YAML files that GitHub shows as a web form
/// (<see href="https://docs.github.com/en/communities/using-templates-to-encourage-useful-issues-and-pull-requests/syntax-for-issue-forms"/>).
/// </summary>
public static class TemplateRenderer
{
    /// <summary>The first line of the rendered pull request template.</summary>
    public const string MarkdownBanner = "<!-- Written by EIP from the templates policy section. Change the policy, not this file. -->";

    /// <summary>The first line of each rendered issue form.</summary>
    public const string YamlBanner = "# Written by EIP from the templates policy section. Change the policy, not this file.";

    /// <summary>The line after a heading that marks a section as optional; <see cref="RepoFileTemplateParser"/> reads it back.</summary>
    public const string OptionalMark = "<!-- eip: optional -->";

    /// <summary>The <c>id</c> and label of the field that every issue form carries.</summary>
    public const string AffectedAreasId = "affected-areas";

    /// <summary>
    /// The files to write, in a fixed order: the pull request template when the source is <c>policy</c> and its path was not refused (at
    /// <see cref="TemplatePaths.CanonicalPullRequestPath"/>, so a policy path in another letter case is written in GitHub's spelling), then the issue forms when
    /// <c>templates.issueForms.enabled</c> is true and the directory was not refused. With <c>source: repo-file</c> the repository's file is its own, so it is never written.
    /// </summary>
    public static IReadOnlyList<RenderedTemplateFile> Render(TemplatesConfig config)
    {
        var files = new List<RenderedTemplateFile>();
        if (config.PullRequest.Source == TemplateSource.Policy && config.PullRequest.Path != null)
            files.Add(new RenderedTemplateFile(TemplatePaths.CanonicalPullRequestPath(config.PullRequest.Path), RenderPullRequestTemplate(config.PullRequest.Sections)));
        if (config.IssueForms.Enabled && config.IssueForms.Directory != null)
            foreach (var form in config.IssueForms.Forms)
                files.Add(new RenderedTemplateFile($"{config.IssueForms.Directory}/{form}.yml", RenderIssueForm(form, config.Areas)));
        return files;
    }

    /// <summary>The pull request template: the banner, then for each section its heading, the optional mark, the hint as an HTML comment, the placeholder and the checkboxes.</summary>
    public static string RenderPullRequestTemplate(IReadOnlyList<TemplateSection> sections)
    {
        var sb = new StringBuilder();
        sb.Append(MarkdownBanner).Append('\n');
        foreach (var section in sections)
        {
            sb.Append('\n').Append("## ").Append(section.Heading).Append('\n');
            if (!section.Required)
                sb.Append('\n').Append(OptionalMark).Append('\n');
            if (section.Hint != null)
                sb.Append('\n').Append("<!-- ").Append(section.Hint).Append(" -->").Append('\n');
            if (section.Placeholder != null)
                sb.Append('\n').Append(section.Placeholder).Append('\n');
            if (section.Checkboxes.Count > 0)
            {
                sb.Append('\n');
                foreach (var box in section.Checkboxes)
                    sb.Append("- [ ] ").Append(box).Append('\n');
            }
        }
        return sb.ToString();
    }

    private sealed record Field(string Id, string Label, string Description);

    private sealed record Form(string Name, string Description, IReadOnlyList<Field> Fields);

    private static readonly IReadOnlyDictionary<string, Form> Forms = new Dictionary<string, Form>(StringComparer.Ordinal)
    {
        ["bug"] = new Form("Bug report", "Something does not work as expected.",
        [
            new Field("what-happened", "What happened", "What you saw, including any error message."),
            new Field("expected", "What you expected", "What should have happened instead."),
            new Field("steps", "Steps to reproduce", "The steps that make the problem happen, one per line.")
        ]),
        ["feature"] = new Form("Feature request", "A new capability or a change to an existing one.",
        [
            new Field("problem", "The problem", "What is hard or impossible today, and for whom."),
            new Field("proposal", "The proposed change", "What should change, and how you will know it works.")
        ]),
        ["chore"] = new Form("Chore", "Maintenance work that changes no behaviour, such as an upgrade or a clean-up.",
        [
            new Field("task", "What needs doing and why", "The work, and the reason it is needed now.")
        ])
    };

    /// <summary>
    /// One issue form: <c>bug</c>, <c>feature</c> or <c>chore</c>. Each has its own text fields, all required, then the "Affected areas" field: a drop-down list
    /// of the names in <c>templates.areas</c> where more than one can be picked, or, when no area is defined, a text box. GitHub writes a submitted form into the
    /// issue body with each field under a <c>### &lt;label&gt;</c> heading, so the areas can be read from the <c>### Affected areas</c> section.
    /// </summary>
    public static string RenderIssueForm(string form, IReadOnlyList<TemplateArea> areas)
    {
        if (!Forms.TryGetValue(form, out var definition))
            throw new ArgumentException($"'{form}' is not one of the built-in issue forms (bug, feature, chore)", nameof(form));

        var sb = new StringBuilder();
        sb.Append(YamlBanner).Append('\n');
        sb.Append("name: ").Append(Quote(definition.Name)).Append('\n');
        sb.Append("description: ").Append(Quote(definition.Description)).Append('\n');
        sb.Append("body:\n");
        foreach (var field in definition.Fields)
        {
            sb.Append("  - type: textarea\n");
            sb.Append("    id: ").Append(field.Id).Append('\n');
            sb.Append("    attributes:\n");
            sb.Append("      label: ").Append(Quote(field.Label)).Append('\n');
            sb.Append("      description: ").Append(Quote(field.Description)).Append('\n');
            sb.Append("    validations:\n");
            sb.Append("      required: true\n");
        }

        if (areas.Count > 0)
        {
            sb.Append("  - type: dropdown\n");
            sb.Append("    id: ").Append(AffectedAreasId).Append('\n');
            sb.Append("    attributes:\n");
            sb.Append("      label: ").Append(Quote("Affected areas")).Append('\n');
            sb.Append("      description: ").Append(Quote("The parts of the code this issue touches, from the list of areas in the EIP policy. Pick one or more.")).Append('\n');
            sb.Append("      multiple: true\n");
            sb.Append("      options:\n");
            foreach (var area in areas)
                sb.Append("        - ").Append(Quote(area.Name)).Append('\n');
        }
        else
        {
            sb.Append("  - type: textarea\n");
            sb.Append("    id: ").Append(AffectedAreasId).Append('\n');
            sb.Append("    attributes:\n");
            sb.Append("      label: ").Append(Quote("Affected areas")).Append('\n');
            sb.Append("      description: ").Append(Quote("The parts of the code this issue touches, one per line.")).Append('\n');
        }
        sb.Append("    validations:\n");
        sb.Append("      required: true\n");
        return sb.ToString();
    }

    /// <summary>A YAML double-quoted scalar: backslash and double quote escaped, and every control character written as an escape, so any text stays one value.</summary>
    internal static string Quote(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (char.IsControl(c))
                        sb.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
