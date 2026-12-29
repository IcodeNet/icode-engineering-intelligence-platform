using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>
/// Reads and checks the <c>templates</c> policy section. Every value that cannot be used is reported as a configuration note (an Info <c>EIP-Config</c>
/// finding in a review run) and replaced by its default, or left out. It never throws for a bad value. Text echoed in a note passes through
/// <see cref="PolicyLoader.SanitiseForMessage"/>, because the policy can come from a pull request.
/// </summary>
public static class TemplatesPolicyLoader
{
    private static readonly Regex AreaName = new("^[A-Za-z0-9][A-Za-z0-9-]*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Reads <c>templates</c> from the policy file. A missing file or section gives the defaults with <see cref="TemplatesConfig.Defined"/> false.</summary>
    public static TemplatesConfig Load(string? policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new TemplatesConfig();
        var root = PolicyLoader.DeserializeRoot(policyPath);
        if (!root.TryGetValue("templates", out var node) || node == null)
            return new TemplatesConfig();
        if (AsMap(node) is not { } section)
            return new TemplatesConfig(); // the validator reports a section that is not a map
        return FromSection(section);
    }

    /// <summary>Reads an already parsed <c>templates</c> section.</summary>
    public static TemplatesConfig FromSection(IReadOnlyDictionary<string, object?> section)
    {
        var warnings = new List<string>();
        var pullRequest = ReadPullRequest(Get(section, "pullRequest"), warnings);
        var issueForms = ReadIssueForms(Get(section, "issueForms"), warnings);
        var areas = ReadAreas(Get(section, "areas"), warnings);
        return new TemplatesConfig { Defined = true, PullRequest = pullRequest, IssueForms = issueForms, Areas = areas, Warnings = warnings };
    }

    private static PullRequestTemplateConfig ReadPullRequest(object? node, List<string> warnings)
    {
        if (AsMap(node) is not { } map)
            return new PullRequestTemplateConfig();

        var source = TemplateSource.Policy;
        if (Text(Get(map, "source")) is { } sourceText)
        {
            switch (sourceText.Trim().ToLowerInvariant())
            {
                case "policy":
                    break;
                case "repo-file":
                    source = TemplateSource.RepoFile;
                    break;
                default:
                    warnings.Add($"templates.pullRequest.source: '{PolicyLoader.SanitiseForMessage(sourceText)}' is not policy or repo-file; using policy, so EIP writes the template from the policy");
                    break;
            }
        }

        var path = ReadPath(map, "path", "templates.pullRequest.path", TemplatesLimits.DefaultPullRequestPath, "the pull request template is neither written nor read", TemplatePaths.CheckPullRequestPath, warnings);
        var sections = Get(map, "sections") is { } raw ? ReadSections(raw, warnings) : TemplatesDefaults.Sections;
        return new PullRequestTemplateConfig { Source = source, Path = path, Sections = sections };
    }

    private static IssueFormsConfig ReadIssueForms(object? node, List<string> warnings)
    {
        if (AsMap(node) is not { } map)
            return new IssueFormsConfig();
        var enabled = PolicyLoader.ParseBool(Text(Get(map, "enabled")), false, out _);
        var directory = ReadPath(map, "directory", "templates.issueForms.directory", TemplatesLimits.DefaultIssueFormsDirectory, "no issue form is written", TemplatePaths.CheckIssueFormsDirectory, warnings);

        IReadOnlyList<string> forms = TemplatesDefaults.FormNames;
        if (Get(map, "forms") is { } formsNode)
        {
            var chosen = new HashSet<string>(StringComparer.Ordinal);
            if (AsList(formsNode) is { } items)
            {
                for (var i = 0; i < items.Count; i++)
                {
                    var name = Text(items[i])?.Trim().ToLowerInvariant() ?? "";
                    if (TemplatesDefaults.FormNames.Contains(name))
                        chosen.Add(name);
                    else
                        warnings.Add($"templates.issueForms.forms[{i}]: '{PolicyLoader.SanitiseForMessage(Text(items[i]))}' is not bug, feature or chore; ignored");
                }
            }
            forms = TemplatesDefaults.FormNames.Where(chosen.Contains).ToList();
        }
        return new IssueFormsConfig { Enabled = enabled, Directory = directory, Forms = forms };
    }

    /// <summary>The signature of the <see cref="TemplatePaths"/> checks: null and the cleaned path when the path can be used, otherwise the reason.</summary>
    private delegate string? PathCheck(string? raw, out string cleaned);

    /// <summary>A path key: the default when it is missing, null (with a note that ends with <paramref name="outcome"/>) when <paramref name="check"/> refuses it.</summary>
    private static string? ReadPath(IReadOnlyDictionary<string, object?> map, string key, string loc, string defaultValue, string outcome, PathCheck check, List<string> warnings)
    {
        if (!map.TryGetValue(key, out var value) || value == null)
            return defaultValue;
        var raw = Text(value);
        if (raw == null)
        {
            warnings.Add($"{loc}: expected a path; {outcome}");
            return null;
        }
        var reason = check(raw, out var cleaned);
        if (reason == null)
            return cleaned;
        warnings.Add($"{loc}: '{PolicyLoader.SanitiseForMessage(raw)}' is refused because {reason}; {outcome}");
        return null;
    }

    private static IReadOnlyList<TemplateSection> ReadSections(object raw, List<string> warnings)
    {
        var result = new List<TemplateSection>();
        if (AsList(raw) is not { } items)
            return result; // the validator reports a value that is not a list
        var headings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            if (i >= TemplatesLimits.MaxSections)
            {
                warnings.Add($"templates.pullRequest.sections: more than {TemplatesLimits.MaxSections} sections; the sections from number {TemplatesLimits.MaxSections + 1} onward are ignored");
                break;
            }
            if (AsMap(items[i]) is { } entry && ReadSection(entry, $"templates.pullRequest.sections[{i}]", headings, warnings) is { } section)
                result.Add(section);
        }
        return result;
    }

    /// <summary>One section, or null (with a note) when its heading cannot be used. <paramref name="headings"/> holds the headings already taken.</summary>
    private static TemplateSection? ReadSection(IReadOnlyDictionary<string, object?> entry, string loc, HashSet<string> headings, List<string> warnings)
    {
        var heading = CleanLine(Text(Get(entry, "heading"))).TrimStart('#').Trim();
        var problem = heading.Length == 0 ? "missing or empty"
            : heading.Length > TemplatesLimits.MaxHeadingLength ? $"longer than {TemplatesLimits.MaxHeadingLength} characters"
            : HasCommentMark(heading) ? CommentMarkProblem
            : !headings.Add(heading) ? $"'{PolicyLoader.SanitiseForMessage(heading)}' is already the heading of an earlier section"
            : null;
        if (problem != null)
        {
            warnings.Add($"{loc}.heading: {problem}; the section is ignored");
            return null;
        }
        return new TemplateSection
        {
            Heading = heading,
            Required = ReadRequired(entry, loc, warnings),
            Hint = ReadHint(entry, "hint", loc, warnings),
            Placeholder = ReadHint(entry, "placeholder", loc, warnings),
            Checkboxes = ReadCheckboxes(Get(entry, "checkboxes"), loc, warnings)
        };
    }

    private static bool ReadRequired(IReadOnlyDictionary<string, object?> entry, string loc, List<string> warnings)
    {
        if (Text(Get(entry, "required")) is not { } text)
            return true;
        var required = PolicyLoader.ParseBool(text, true, out var recognised);
        if (!recognised)
            warnings.Add($"{loc}.required: '{PolicyLoader.SanitiseForMessage(text)}' is not a boolean; using true");
        return required;
    }

    private static string? ReadHint(IReadOnlyDictionary<string, object?> entry, string key, string loc, List<string> warnings)
    {
        var text = CleanLine(Text(Get(entry, key)));
        if (text.Length == 0)
            return null;
        if (text.Length > TemplatesLimits.MaxHintLength)
        {
            warnings.Add($"{loc}.{key}: longer than {TemplatesLimits.MaxHintLength} characters; ignored");
            return null;
        }
        if (HasCommentMark(text))
        {
            warnings.Add($"{loc}.{key}: {CommentMarkProblem}; ignored");
            return null;
        }
        if (key == "placeholder" && StartsABlock(text))
        {
            var advice = text.StartsWith('<') ? "; to keep it, write it without the leading '<', for example 'Describe the change'" : "";
            warnings.Add($"{loc}.placeholder: starts with '#', a code fence (``` or ~~~), '<' (an HTML block such as <pre>) or a checkbox ('- [ ]' or '1. [ ]'), so it would change the template's structure instead of being example text; ignored{advice}");
            return null;
        }
        return text;
    }

    private static IReadOnlyList<string> ReadCheckboxes(object? node, string loc, List<string> warnings)
    {
        if (AsList(node) is not { } items)
            return Array.Empty<string>();
        var result = new List<string>();
        for (var i = 0; i < items.Count; i++)
        {
            if (i >= TemplatesLimits.MaxCheckboxes)
            {
                warnings.Add($"{loc}.checkboxes: more than {TemplatesLimits.MaxCheckboxes} checkboxes; the checkboxes from number {TemplatesLimits.MaxCheckboxes + 1} onward are ignored");
                break;
            }
            var text = CleanLine(Text(items[i]));
            if (CheckboxProblem(text) is { } problem)
                warnings.Add($"{loc}.checkboxes[{i}]: {problem}; ignored");
            else
                result.Add(text);
        }
        return result;
    }

    private static string? CheckboxProblem(string text) =>
        text.Length == 0 ? "empty"
        : text.Length > TemplatesLimits.MaxCheckboxLength ? $"longer than {TemplatesLimits.MaxCheckboxLength} characters"
        : HasCommentMark(text) ? CommentMarkProblem
        : null;

    private static IReadOnlyList<TemplateArea> ReadAreas(object? node, List<string> warnings)
    {
        if (AsMap(node) is not { } map)
            return Array.Empty<TemplateArea>();
        var result = new List<TemplateArea>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawName, value) in map)
        {
            if (result.Count >= TemplatesLimits.MaxAreas)
            {
                warnings.Add($"templates.areas: more than {TemplatesLimits.MaxAreas} areas; the areas after the first {TemplatesLimits.MaxAreas} are ignored");
                break;
            }
            if (ReadArea(rawName.Trim(), value, names, warnings) is { } area)
                result.Add(area);
        }
        return result;
    }

    /// <summary>One area, or null (with a note) when its name or globs cannot be used. <paramref name="names"/> holds the names already taken.</summary>
    private static TemplateArea? ReadArea(string name, object? value, HashSet<string> names, List<string> warnings)
    {
        var loc = $"templates.areas.{PolicyLoader.SanitiseForMessage(name)}";
        if (AreaNameProblem(name) is { } nameProblem)
        {
            warnings.Add($"{loc}: {nameProblem}; the area is ignored");
            return null;
        }
        if (!names.Add(name))
        {
            warnings.Add($"{loc}: the same name as an earlier area, in another letter case; the area is ignored");
            return null;
        }
        if (AsList(value) is not { } items)
            return null; // the validator reports a value that is not a list
        var globs = items.Select(item => CleanLine(Text(item))).Where(glob => glob.Length > 0).ToList();
        if (GlobsProblem(globs) is { } globsProblem)
        {
            warnings.Add($"{loc}: {globsProblem}; the area is ignored");
            return null;
        }
        return new TemplateArea(name, globs);
    }

    private static string? AreaNameProblem(string name)
    {
        if (name.Length == 0 || name.Length > TemplatesLimits.MaxAreaNameLength || !IsAreaName(name))
            return $"an area name has 1 to {TemplatesLimits.MaxAreaNameLength} letters, digits and hyphens, and starts with a letter or digit";
        // A precaution: GitHub writes "None" into the issue body for a field nobody answered, so an area called none would look like no answer.
        if (string.Equals(name, "none", StringComparison.OrdinalIgnoreCase))
            return "'none' is not allowed as an area name, as a precaution: GitHub shows \"None\" for an issue form field that nobody answered, so an area called none could not be told apart from no answer";
        return null;
    }

    private static string? GlobsProblem(IReadOnlyList<string> globs)
    {
        if (globs.Count == 0)
            return "no path globs";
        if (globs.Count > TemplatesLimits.MaxGlobsPerArea)
            return $"more than {TemplatesLimits.MaxGlobsPerArea} globs";
        if (globs.Any(glob => glob.Length > CustomRuleLimits.MaxGlobLength))
            return $"a glob is longer than {CustomRuleLimits.MaxGlobLength} characters";
        return null;
    }

    private static bool IsAreaName(string name)
    {
        try
        {
            return AreaName.IsMatch(name);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>The note for a value that holds a mark that starts or ends an HTML comment.</summary>
    private const string CommentMarkProblem = "holds '<!--' or '-->', the marks that start and end an HTML comment, which could hide or break the rest of the template";

    /// <summary>True when <paramref name="text"/> holds <c>&lt;!--</c> or <c>--&gt;</c>, which would open or close an HTML comment in the rendered template.</summary>
    private static bool HasCommentMark(string text) =>
        text.Contains("<!--", StringComparison.Ordinal) || text.Contains("-->", StringComparison.Ordinal);

    /// <summary>
    /// True when a placeholder starts a Markdown block that would change the template's structure: a heading (<c>#</c>), a code fence (<c>```</c> or <c>~~~</c>),
    /// an HTML block (<c>&lt;</c>, for example <c>&lt;pre&gt;</c> or <c>&lt;script&gt;</c>), or a checkbox: a bullet one (<c>- [ ]</c>, also with <c>*</c> or
    /// <c>+</c>) or a numbered one (<c>1. [ ]</c> or <c>1) [ ]</c>), ticked or not.
    /// </summary>
    internal static bool StartsABlock(string text) =>
        text.StartsWith('#')
        || text.StartsWith('<')
        || text.StartsWith("```", StringComparison.Ordinal)
        || text.StartsWith("~~~", StringComparison.Ordinal)
        || IsMatch(CheckboxStart, text);

    private static readonly Regex CheckboxStart = new(@"^([-*+]|[0-9]{1,9}[.)])\s*\[[ xX]?\]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsMatch(Regex regex, string text)
    {
        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return true; // refuse what could not be checked
        }
    }

    /// <summary>One line of text: unsafe characters removed, line breaks folded to spaces, trimmed.</summary>
    private static string CleanLine(string? value) => TextNormaliser.StripUnsafeCharacters(value).Trim();

    private static object? Get(IReadOnlyDictionary<string, object?> map, string key) => map.TryGetValue(key, out var value) ? value : null;

    /// <summary>A scalar as text; null for a missing value, a map or a list.</summary>
    private static string? Text(object? value) => value switch
    {
        null => null,
        string s => s,
        System.Collections.IEnumerable => null,
        _ => value.ToString()
    };

    /// <summary>A map with string keys, whichever dictionary type the YAML reader produced; null for anything else.</summary>
    internal static IReadOnlyDictionary<string, object?>? AsMap(object? value) => value switch
    {
        Dictionary<object, object> d => d.Where(kv => kv.Key != null).ToDictionary(kv => kv.Key.ToString() ?? "", kv => (object?)kv.Value, StringComparer.Ordinal),
        Dictionary<string, object> s => s.ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.Ordinal),
        _ => null
    };

    private static IReadOnlyList<object?>? AsList(object? value) =>
        value is null or string || AsMap(value) != null ? null : value is IEnumerable<object> seq ? seq.Cast<object?>().ToList() : null;
}

/// <summary>
/// Checks the paths that the <c>templates</c> policy section names before a file is written there or the path is passed to <c>git cat-file blob</c>. The policy can
/// come from a pull request, so only the places where GitHub reads these files are accepted, and a path that git could read as an option, that could
/// leave the repository, that reaches into <c>.git</c> or <c>.github/workflows</c>, or that is absolute is refused.
/// </summary>
public static class TemplatePaths
{
    /// <summary>The places where GitHub reads a pull request template, compared without regard to letter case.</summary>
    public static IReadOnlyList<string> PullRequestLocations { get; } = [".github/pull_request_template.md", "docs/pull_request_template.md", "pull_request_template.md"];

    /// <summary>The folder where GitHub reads issue forms, compared without regard to letter case.</summary>
    public const string IssueFormsLocation = ".github/ISSUE_TEMPLATE";

    /// <summary>
    /// Returns null when <paramref name="raw"/> is a safe relative path, with <paramref name="cleaned"/> set to the path without a leading <c>./</c>; otherwise
    /// the reason it is refused, in plain words: empty; white space at either end; longer than <see cref="TemplatesLimits.MaxPathLength"/> characters; a
    /// control or invisible character; it starts with <c>-</c>; it contains <c>..</c>; it is absolute; it holds a backslash; an empty or <c>.</c> segment or a
    /// trailing <c>/</c>; a <c>.git</c> segment; or it is under <c>.github/workflows/</c> (letter case ignored for the last two).
    /// </summary>
    public static string? Check(string? raw, out string cleaned)
    {
        cleaned = "";
        if (string.IsNullOrEmpty(raw) || raw.Trim().Length == 0)
            return "it is empty";
        if ((TextProblem(raw) ?? EscapeProblem(raw)) is { } problem)
            return problem;
        var path = raw;
        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        if ((ShapeProblem(path) ?? ProtectedProblem(path)) is { } shape)
            return shape;
        cleaned = path;
        return null;
    }

    /// <summary>
    /// <see cref="Check"/>, and the path must be one of <see cref="PullRequestLocations"/>, letter case ignored. The path must be ASCII, so a lookalike letter
    /// such as the long s (U+017F, which upper-cases to S) cannot match. <paramref name="cleaned"/> keeps the policy's spelling (without a leading <c>./</c>),
    /// because git matches paths with letter case: a repository's own template (<c>source: repo-file</c>) is read at exactly that path. EIP writes the file at
    /// <see cref="CanonicalPullRequestPath"/> instead.
    /// </summary>
    public static string? CheckPullRequestPath(string? raw, out string cleaned)
    {
        if (Check(raw, out cleaned) is { } problem)
            return problem;
        if (NonAsciiProblem(cleaned) is { } nonAscii)
        {
            cleaned = "";
            return nonAscii;
        }
        if (IsPullRequestLocation(cleaned))
            return null;
        cleaned = "";
        return "GitHub reads a pull request template only at .github/pull_request_template.md, docs/pull_request_template.md or pull_request_template.md in the repository root";
    }

    /// <summary>
    /// <see cref="Check"/>, and the folder must be <see cref="IssueFormsLocation"/>, letter case ignored and ASCII only. <paramref name="cleaned"/> is
    /// <see cref="IssueFormsLocation"/> in its own spelling, <c>.github/ISSUE_TEMPLATE</c>.
    /// </summary>
    public static string? CheckIssueFormsDirectory(string? raw, out string cleaned)
    {
        if (Check(raw, out cleaned) is { } problem)
            return problem;
        if (NonAsciiProblem(cleaned) is { } nonAscii)
        {
            cleaned = "";
            return nonAscii;
        }
        if (string.Equals(cleaned, IssueFormsLocation, StringComparison.OrdinalIgnoreCase))
        {
            cleaned = IssueFormsLocation;
            return null;
        }
        cleaned = "";
        return "GitHub reads issue forms only from .github/ISSUE_TEMPLATE";
    }

    /// <summary>The reason a path with a character outside ASCII is refused, or null when every character is ASCII.</summary>
    private static string? NonAsciiProblem(string path) =>
        path.All(char.IsAscii)
            ? null
            : "it holds a character outside ASCII (plain English letters, digits and punctuation), such as the long s (ſ), which could pass for a letter of one of the places GitHub reads";

    /// <summary>
    /// The entry of <see cref="PullRequestLocations"/> that <paramref name="path"/> names, in the entry's own spelling, for example
    /// <c>.github/pull_request_template.md</c> for <c>.GITHUB/PULL_REQUEST_TEMPLATE.md</c>; <paramref name="path"/> itself when it names none. EIP writes the
    /// pull request template at this path.
    /// </summary>
    public static string CanonicalPullRequestPath(string path) =>
        PullRequestLocations.FirstOrDefault(location => string.Equals(location, path, StringComparison.OrdinalIgnoreCase)) ?? path;

    /// <summary>True when <paramref name="path"/> is one of <see cref="PullRequestLocations"/>, letter case ignored.</summary>
    public static bool IsPullRequestLocation(string path) => PullRequestLocations.Contains(path, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Why the rendered files must not be written, or null. Each path must pass <see cref="Check"/> and be a pull request template location or a built-in form
    /// (<c>bug.yml</c>, <c>feature.yml</c> or <c>chore.yml</c>) directly in <see cref="IssueFormsLocation"/>, and no path may equal another or lie inside
    /// another, letter case ignored, so the template can never collide with a form file or with the forms folder.
    /// </summary>
    public static string? TargetProblem(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            if (Check(path, out var cleaned) is { } problem)
                return $"{path}: {problem}";
            if (!IsPullRequestLocation(cleaned) && !IsFormLocation(cleaned))
                return $"{path}: it is not a place where GitHub reads a pull request template or an issue form";
        }
        for (var i = 0; i < paths.Count; i++)
            for (var j = 0; j < paths.Count; j++)
                if (i != j && (string.Equals(paths[i], paths[j], StringComparison.OrdinalIgnoreCase)
                               || paths[j].StartsWith(paths[i] + "/", StringComparison.OrdinalIgnoreCase)))
                    return $"{paths[i]}: it collides with {paths[j]}";
        return null;
    }

    private static bool IsFormLocation(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash > 0
            && string.Equals(path[..slash], IssueFormsLocation, StringComparison.OrdinalIgnoreCase)
            && TemplatesDefaults.FormNames.Any(form => string.Equals(path[(slash + 1)..], form + ".yml", StringComparison.Ordinal));
    }

    /// <summary>White space at either end, length, and control or invisible characters.</summary>
    private static string? TextProblem(string raw)
    {
        if (raw.Trim() != raw)
            return "it starts or ends with white space";
        if (raw.Length > TemplatesLimits.MaxPathLength)
            return $"it is longer than {TemplatesLimits.MaxPathLength} characters";
        if (raw.Any(TextNormaliser.IsUnsafeForMessage))
            return "it holds a control or invisible character";
        return null;
    }

    /// <summary>The ways a path could be read as an option or lead outside the repository.</summary>
    private static string? EscapeProblem(string raw)
    {
        if (raw.StartsWith('-'))
            return "it starts with '-', so git could read it as an option";
        if (raw.Contains("..", StringComparison.Ordinal))
            return "it contains '..', which could lead outside the repository";
        if (IsAbsolute(raw))
            return "it is absolute; write it relative to the repository root";
        if (raw.Contains('\\'))
            return "it holds a backslash; write it with '/'";
        return null;
    }

    private static string? ShapeProblem(string path) =>
        path.Length == 0 || path.EndsWith('/') || path.Split('/').Any(segment => segment.Length == 0 || segment == ".")
            ? "it is not a plain relative path such as .github/pull_request_template.md: it has an empty or '.' segment or ends with '/'"
            : null;

    /// <summary>The folders that a template must never reach: git's own data and the workflows that GitHub Actions runs.</summary>
    private static string? ProtectedProblem(string path)
    {
        if (path.Split('/').Any(segment => string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase)))
            return "it has a '.git' segment, which is git's own data";
        if (path.StartsWith(".github/workflows/", StringComparison.OrdinalIgnoreCase) || string.Equals(path, ".github/workflows", StringComparison.OrdinalIgnoreCase))
            return "it is under .github/workflows/, where GitHub Actions reads workflows";
        return null;
    }

    private static bool IsAbsolute(string raw) =>
        raw.StartsWith('/') || raw.StartsWith('~') || (raw.Length >= 2 && raw[1] == ':' && char.IsAsciiLetter(raw[0]));
}
