using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>Safety limits for ingesting scanner results. The policy and the scanner output can both describe a pull request, so every value is bounded.</summary>
public static class IngestLimits
{
    /// <summary>Sources read from the policy. Later sources are ignored and reported.</summary>
    public const int MaxSources = 20;
    /// <summary>Largest SARIF file read, in bytes (10 MB).</summary>
    public const long MaxFileBytes = 10L * 1024 * 1024;
    /// <summary>Most SARIF files read in one run, over all sources.</summary>
    public const int MaxFiles = 50;
    /// <summary>Most entries listed in the ingest directory; the listing stops there and the run says so.</summary>
    public const int MaxEntriesListed = 2000;
    /// <summary>Deepest sub-directory listed under the ingest directory.</summary>
    public const int MaxDepth = 5;
    /// <summary>Findings one source reports when the policy sets no <c>maxFindings</c>.</summary>
    public const int DefaultMaxFindings = 200;
    /// <summary>Largest <c>maxFindings</c> a source may set.</summary>
    public const int MaxFindingsCeiling = 2000;
    /// <summary>Results read from one SARIF file; further results are ignored and the run says so.</summary>
    public const int MaxResultsPerFile = 20000;
    /// <summary>In-scope results one source holds before it ranks them and keeps <c>maxFindings</c>.</summary>
    public const int MaxCandidatesPerSource = 20000;
    /// <summary>Longest message kept, in characters; longer text is cut.</summary>
    public const int MaxMessageLength = 500;
    /// <summary>Longest message text, in characters, that the credential masker reads before the message is cut; longer text is taken back to a whitespace break first.</summary>
    public const int MaxMaskInputLength = 2000;
    /// <summary>Longest artefact path accepted, in characters.</summary>
    public const int MaxPathLength = 1024;
    /// <summary>Deepest JSON nesting accepted in a SARIF file.</summary>
    public const int MaxJsonDepth = 64;
    /// <summary>Longest source name, in characters.</summary>
    public const int MaxNameLength = 32;
}

/// <summary>Which results of a source are reported.</summary>
public enum IngestScope
{
    /// <summary>Results in a file the pull request changes (the default).</summary>
    Changed,
    /// <summary>Results on a line the pull request adds; a result with no line, or in a file whose diff cannot be followed, counts as in the changed file.</summary>
    Lines,
    /// <summary>Every result whose location is inside the repository, or that has no location.</summary>
    All
}

/// <summary>One validated entry of the <c>ingest</c> policy list: a named scanner whose SARIF output is read.</summary>
public sealed record IngestSource
{
    /// <summary>The severity each SARIF level gets when the policy sets no <c>severityMap</c>.</summary>
    public static IReadOnlyDictionary<string, Severity> DefaultSeverityMap { get; } = new Dictionary<string, Severity>(StringComparer.OrdinalIgnoreCase)
    {
        ["error"] = Severity.Major,
        ["warning"] = Severity.Minor,
        ["note"] = Severity.Info,
        ["none"] = Severity.Info
    };

    /// <summary>The names a SARIF level can take in <see cref="SeverityMap"/>.</summary>
    public static IReadOnlyList<string> Levels { get; } = new[] { "error", "warning", "note", "none" };

    /// <summary>The source name; it prefixes every rule id (<c>name.RULE</c>).</summary>
    public required string Name { get; init; }
    /// <summary>A file or glob, relative to the ingest directory.</summary>
    public required string Pattern { get; init; }
    /// <summary>True (default): the source's findings never gate. False: they gate like deterministic findings.</summary>
    public bool Advisory { get; init; } = true;
    public IngestScope Scope { get; init; } = IngestScope.Changed;
    /// <summary>SARIF level (error, warning, note, none) to EIP severity. Holds every level.</summary>
    public IReadOnlyDictionary<string, Severity> SeverityMap { get; init; } = DefaultSeverityMap;
    /// <summary>Findings reported; the most severe are kept.</summary>
    public int MaxFindings { get; init; } = IngestLimits.DefaultMaxFindings;
    /// <summary>An <c>eip-ignore</c> marker in a changed file can suppress the source's findings. Defaults to <see cref="Advisory"/>: true for an advisory source, false for a gating one. False means only policy suppressions can.</summary>
    public bool AllowInlineSuppression { get; init; } = true;
    /// <summary>True when the policy says the source is a secret scanner (<c>secrets: true</c>): every finding it reports is a secret finding (<see cref="Finding.IsSecret"/>). The policy cannot turn the marking off: a known scanner name or a rule tagged <c>secret</c> marks a finding whatever this says.</summary>
    public bool Secrets { get; init; }

    /// <summary>True when every finding of the source is a secret finding: <see cref="Secrets"/> is set, or <see cref="Name"/> is that of a known secret scanner (<see cref="SecretFindings.IsSecretScannerName"/>).</summary>
    public bool IsSecretSource => Secrets || SecretFindings.IsSecretScannerName(Name);
}

/// <summary>The <c>ingest</c> section after validation. <see cref="Warnings"/> describe skipped sources and ignored values.</summary>
public sealed record IngestConfig
{
    public IReadOnlyList<IngestSource> Sources { get; init; } = Array.Empty<IngestSource>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>Reads the <c>ingest</c> section of the policy.</summary>
public static class IngestPolicy
{
    private static readonly Regex NamePattern = new(
        "^[A-Za-z][A-Za-z0-9_-]{0,31}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Loads and validates the <c>ingest</c> list. A source with a missing or malformed name, a repeated name, or a missing or
    /// unusable path is skipped and reported in <see cref="IngestConfig.Warnings"/>; the other sources still run. An unrecognised
    /// <c>advisory</c> value becomes true and an unrecognised <c>allowInlineSuppression</c> value becomes false and an unrecognised <c>secrets</c> value becomes true (each the safer
    /// reading), an unknown <c>scope</c> becomes <c>changed</c>, a bad <c>maxFindings</c> becomes the default, and an unusable
    /// <c>severityMap</c> entry keeps the default for that level, each with a warning. A missing section returns no sources and no warnings.
    /// </summary>
    public static IngestConfig Load(string? policyPath)
    {
        if (string.IsNullOrEmpty(policyPath) || !File.Exists(policyPath))
            return new IngestConfig();
        var root = PolicyLoader.DeserializeRoot(policyPath);
        if (!root.TryGetValue("ingest", out var raw) || raw == null)
            return new IngestConfig();

        var warnings = new List<string>();
        if (raw is not IEnumerable<object> items || raw is string)
        {
            warnings.Add("ingest: expected a list of sources; no scanner results are read");
            return new IngestConfig { Warnings = warnings };
        }

        var list = items.ToList();
        var sources = new List<IngestSource>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < list.Count; i++)
        {
            if (i >= IngestLimits.MaxSources)
            {
                warnings.Add($"ingest: more than {IngestLimits.MaxSources} sources; the sources from number {IngestLimits.MaxSources + 1} onward are ignored");
                break;
            }
            var loc = $"ingest[{i}]";
            var entry = AsMap(list[i]);
            if (entry == null)
            {
                warnings.Add($"{loc}: expected a map; source skipped");
                continue;
            }

            var name = GetString(entry, "name")?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                warnings.Add($"{loc}: name is missing; source skipped");
                continue;
            }
            if (!NamePattern.IsMatch(name))
            {
                warnings.Add($"{loc}: name '{PolicyLoader.SanitiseForMessage(name)}' is not valid (start with a letter, then letters, digits, '_' or '-', at most {IngestLimits.MaxNameLength} characters); source skipped");
                continue;
            }
            if (!names.Add(name))
            {
                warnings.Add($"{loc}: name '{name}' is used by an earlier source; source skipped");
                continue;
            }
            loc = $"{loc} (source '{name}')";

            var pattern = NormalisePattern(GetString(entry, "path"));
            if (string.IsNullOrEmpty(pattern))
            {
                warnings.Add($"{loc}: path is missing; source skipped");
                continue;
            }
            if (pattern.Length > CustomRuleLimits.MaxGlobLength)
            {
                warnings.Add($"{loc}: path is longer than {CustomRuleLimits.MaxGlobLength} characters; source skipped");
                continue;
            }
            if (pattern.StartsWith('/') || (pattern.Length >= 2 && pattern[1] == ':') || pattern.Split('/').Contains(".."))
            {
                warnings.Add($"{loc}: path must be relative to the ingest directory and must not contain '..'; source skipped");
                continue;
            }

            var advisory = true;
            if (GetString(entry, "advisory") is { } advisoryText)
            {
                advisory = PolicyLoader.ParseBool(advisoryText, true, out var recognised);
                if (!recognised)
                    warnings.Add($"{loc}: advisory '{PolicyLoader.SanitiseForMessage(advisoryText)}' is not a boolean; using true, so the source never gates");
            }

            // A gating source does not accept inline markers unless the policy says so: a pull request controls the files it changes.
            var allowInline = advisory;
            if (GetString(entry, "allowInlineSuppression") is { } inlineText)
            {
                allowInline = PolicyLoader.ParseBool(inlineText, false, out var recognised);
                if (!recognised)
                    warnings.Add($"{loc}: allowInlineSuppression '{PolicyLoader.SanitiseForMessage(inlineText)}' is not a boolean; using false, so inline markers do not suppress the source");
            }

            // A source marked as a secret scanner reports secret findings (never dismissed, never a SARIF suppression); an unrecognised value reads as true, the safer reading.
            var secrets = false;
            if (GetString(entry, "secrets") is { } secretsText)
            {
                secrets = PolicyLoader.ParseBool(secretsText, true, out var recognised);
                if (!recognised)
                    warnings.Add($"{loc}: secrets '{PolicyLoader.SanitiseForMessage(secretsText)}' is not a boolean; using true, so the source's findings are treated as secrets");
            }

            var scope = IngestScope.Changed;
            if (GetString(entry, "scope") is { } scopeText)
            {
                switch (scopeText.Trim().ToLowerInvariant())
                {
                    case "changed":
                        scope = IngestScope.Changed;
                        break;
                    case "lines":
                        scope = IngestScope.Lines;
                        break;
                    case "all":
                        scope = IngestScope.All;
                        break;
                    default:
                        warnings.Add($"{loc}: scope '{PolicyLoader.SanitiseForMessage(scopeText)}' is not changed, lines or all; using changed");
                        break;
                }
            }

            var maxFindings = IngestLimits.DefaultMaxFindings;
            if (GetString(entry, "maxFindings") is { } maxText)
            {
                if (!int.TryParse(maxText.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                {
                    // Not a number: PolicyValidator reports it; the default applies.
                }
                else if (parsed < 1)
                {
                    warnings.Add($"{loc}: maxFindings '{PolicyLoader.SanitiseForMessage(maxText)}' is below 1; using {IngestLimits.DefaultMaxFindings}");
                }
                else if (parsed > IngestLimits.MaxFindingsCeiling)
                {
                    warnings.Add($"{loc}: maxFindings {parsed} is over the limit; using {IngestLimits.MaxFindingsCeiling}");
                    maxFindings = IngestLimits.MaxFindingsCeiling;
                }
                else
                {
                    maxFindings = parsed;
                }
            }

            sources.Add(new IngestSource
            {
                Name = name,
                Pattern = pattern,
                Advisory = advisory,
                Scope = scope,
                SeverityMap = ReadSeverityMap(entry, loc, warnings),
                MaxFindings = maxFindings,
                AllowInlineSuppression = allowInline,
                Secrets = secrets
            });
        }
        return new IngestConfig { Sources = sources, Warnings = warnings };
    }

    private static IReadOnlyDictionary<string, Severity> ReadSeverityMap(Dictionary<object, object> entry, string loc, List<string> warnings)
    {
        var map = new Dictionary<string, Severity>(IngestSource.DefaultSeverityMap, StringComparer.OrdinalIgnoreCase);
        if (!entry.TryGetValue("severityMap", out var raw) || raw == null)
            return map;
        var given = AsMap(raw);
        if (given == null)
        {
            warnings.Add($"{loc}: severityMap is not a map; using the default mapping");
            return map;
        }
        foreach (var kv in given)
        {
            var level = kv.Key?.ToString()?.Trim().ToLowerInvariant() ?? "";
            if (!IngestSource.Levels.Contains(level))
            {
                warnings.Add($"{loc}: severityMap key '{PolicyLoader.SanitiseForMessage(level)}' is not error, warning, note or none; ignored");
                continue;
            }
            var text = kv.Value?.ToString()?.Trim() ?? "";
            var severityName = Enum.GetNames<Severity>().FirstOrDefault(n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase));
            if (severityName == null)
            {
                warnings.Add($"{loc}: severityMap.{level} '{PolicyLoader.SanitiseForMessage(text)}' is not Info, Minor, Major or Blocker; using {map[level]}");
                continue;
            }
            map[level] = Enum.Parse<Severity>(severityName);
        }
        return map;
    }

    private static string NormalisePattern(string? value)
    {
        var text = TextNormaliser.StripUnsafeCharacters(value).Trim().Replace('\\', '/');
        while (text.StartsWith("./", StringComparison.Ordinal))
            text = text[2..];
        return text;
    }

    private static string? GetString(Dictionary<object, object> map, string key) =>
        map.TryGetValue(key, out var value) ? value?.ToString() : null;

    private static Dictionary<object, object>? AsMap(object? value)
    {
        switch (value)
        {
            case Dictionary<object, object> map:
                return map;
            case Dictionary<string, object> stringMap:
                return stringMap.ToDictionary(kv => (object)kv.Key, kv => kv.Value);
            default:
                return null;
        }
    }
}
