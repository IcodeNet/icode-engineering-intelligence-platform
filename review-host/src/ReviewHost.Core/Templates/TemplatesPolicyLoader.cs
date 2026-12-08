using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>
/// Reads and checks the <c>templates</c> policy section. Every value that cannot be used is reported as a configuration note (an Info <c>EIP-Config</c>
/// finding in a review run) and replaced by its default, or left out. It never throws for a bad value. Text echoed in a note passes through
/// <see cref="PolicyLoader.SanitiseForMessage"/>, because the policy can come from a pull request.
/// </summary>
public static class TemplatesPolicyLoader
{
    private static readonly Regex AreaName = new("^[A-Za-z0-9-]+$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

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

        var path = ReadPath(map, "path", "templates.pullRequest.path", TemplatesLimits.DefaultPullRequestPath, "the pull request template is neither written nor read", warnings);
        var sections = Get(map, "sections") is { } raw ? ReadSections(raw, warnings) : TemplatesDefaults.Sections;
        return new PullRequestTemplateConfig { Source = source, Path = path, Sections = sections };
    }

    private static IssueFormsConfig ReadIssueForms(object? node, List<string> warnings)
    {
        if (AsMap(node) is not { } map)
            return new IssueFormsConfig();
        var enabled = PolicyLoader.ParseBool(Text(Get(map, "enabled")), false, out _);
        var directory = ReadPath(map, "directory", "templates.issueForms.directory", TemplatesLimits.DefaultIssueFormsDirectory, "no issue form is written", warnings);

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

    /// <summary>A path key: the default when it is missing, null (with a note that ends with <paramref name="outcome"/>) when <see cref="TemplatePaths.Check"/> refuses it.</summary>
    private static string? ReadPath(IReadOnlyDictionary<string, object?> map, string key, string loc, string defaultValue, string outcome, List<string> warnings)
    {
        if (!map.TryGetValue(key, out var value) || value == null)
            return defaultValue;
        var raw = Text(value);
        if (raw == null)
        {
            warnings.Add($"{loc}: expected a path; {outcome}");
            return null;
        }
        var reason = TemplatePaths.Check(raw, out var cleaned);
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
        if (text.Contains("<!--", StringComparison.Ordinal) || text.Contains("-->", StringComparison.Ordinal))
        {
            warnings.Add($"{loc}.{key}: holds '<!--' or '-->', the marks that start and end an HTML comment; ignored");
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
            if (text.Length == 0)
                warnings.Add($"{loc}.checkboxes[{i}]: empty; ignored");
            else if (text.Length > TemplatesLimits.MaxCheckboxLength)
                warnings.Add($"{loc}.checkboxes[{i}]: longer than {TemplatesLimits.MaxCheckboxLength} characters; ignored");
            else
                result.Add(text);
        }
        return result;
    }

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
            return $"an area name has 1 to {TemplatesLimits.MaxAreaNameLength} letters, digits and hyphens";
        // GitHub refuses an issue form whose drop-down list offers the option "None", because it uses that word for "no choice".
        if (string.Equals(name, "none", StringComparison.OrdinalIgnoreCase))
            return "'none' cannot be an area name, because GitHub issue forms keep the word for \"no choice\"";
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
/// Checks a path that the <c>templates</c> policy section names before it is written to or passed to <c>git show</c>. The policy can come from a pull request,
/// so a path that git could read as an option, that could leave the repository, or that is absolute is refused.
/// </summary>
public static class TemplatePaths
{
    /// <summary>
    /// Returns null when <paramref name="raw"/> can be used, with <paramref name="cleaned"/> set to the path without a leading <c>./</c>; otherwise the reason
    /// it is refused, in plain words: empty, longer than <see cref="TemplatesLimits.MaxPathLength"/>, it starts with <c>-</c>, it contains <c>..</c>, it is
    /// absolute, or it holds a backslash, a control character or white space at either end.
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
        if (path.Length == 0 || path.EndsWith('/') || path.Split('/').Any(segment => segment.Length == 0 || segment == "."))
            return "it is not a plain relative path such as .github/pull_request_template.md";
        cleaned = path;
        return null;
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

    private static bool IsAbsolute(string raw) =>
        raw.StartsWith('/') || raw.StartsWith('~') || (raw.Length >= 2 && raw[1] == ':' && char.IsAsciiLetter(raw[0]));
}
