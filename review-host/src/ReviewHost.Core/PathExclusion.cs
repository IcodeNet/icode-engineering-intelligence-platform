using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>The <c>paths</c> section of the policy after validation. <see cref="Warnings"/> describe ignored globs.</summary>
public sealed record PathsConfig
{
    /// <summary>Globs of the files that no check analyses. Defaults to <see cref="PathExclusion.DefaultExclude"/> when the policy does not set <c>paths.exclude</c>.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = PathExclusion.DefaultExclude;

    /// <summary>Problems found while reading the section.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// The repository-wide path exclusion (<c>paths.exclude</c>). A changed file that matches a glob is removed from the file list and from the
/// unified diff before any check runs, so generated, vendored and lock files produce no finding and count towards no PR risk total.
/// The globs use the dialect of custom rules (<see cref="CustomRuleGlob"/>): <c>**</c> spans directories, <c>*</c> and <c>?</c> stay inside one
/// path segment, and the whole repository-relative path must match, ignoring case. <c>SecretScan</c> and SARIF ingest read the whole change
/// (<see cref="ReviewContext.AllChangedFiles"/>), because a secret in a generated file leaks all the same; <c>secretScan.excludePaths</c> removes a path from the secret scan.
/// </summary>
public static class PathExclusion
{
    /// <summary>Most globs read from one list; later entries are ignored and reported.</summary>
    public const int MaxGlobs = 100;

    /// <summary>The globs used when the policy does not set <c>paths.exclude</c>: dependency and build output, vendored code, generated code, lock files, snapshots and minified scripts.</summary>
    public static IReadOnlyList<string> DefaultExclude { get; } =
    [
        "**/node_modules/**",
        "**/dist/**",
        "**/vendor/**",
        "**/generated/**",
        "**/*.lock",
        "**/package-lock.json",
        "**/pnpm-lock.yaml",
        "**/*.snap",
        "**/*.min.js"
    ];

    /// <summary>
    /// True when <paramref name="path"/> (repository-relative, as git writes it) matches one of <paramref name="globs"/>. A backslash in the path is
    /// part of a file name, not a folder separator, so <c>vendor\x.js</c> is not under <c>vendor/</c>. A name that is not valid UTF-8 is excluded only when
    /// the glob matches both its readings (<see cref="CustomRuleGlob.MatchesEveryReading"/>), so an exclude never hides more than it did when such a name read as text.
    /// </summary>
    public static bool IsExcluded(IReadOnlyList<string> globs, string path)
    {
        foreach (var glob in globs)
        {
            if (CustomRuleGlob.MatchesEveryReading(glob, path))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns <paramref name="context"/> without the files that match <paramref name="globs"/>: the same file list and diff, minus the excluded paths.
    /// The whole change stays available as <see cref="ReviewContext.AllChangedFiles"/> and <see cref="ReviewContext.FullUnifiedDiff"/>.
    /// The context itself is returned when nothing matches.
    /// </summary>
    public static ReviewContext Apply(ReviewContext context, IReadOnlyList<string> globs)
    {
        if (globs.Count == 0)
            return context;

        var files = context.ChangedFiles;
        var kept = files.Where(f => !IsExcluded(globs, f)).ToList();
        var diff = context.UnifiedDiff;
        var filteredDiff = diff == null ? null : UnifiedDiffLines.RemoveFiles(diff, p => IsExcluded(globs, p));
        if (kept.Count == files.Count && string.Equals(filteredDiff, diff, StringComparison.Ordinal))
            return context;

        var excludedCount = files.Count - kept.Count;
        if (excludedCount > 0)
            context.Limits.Record("Paths", AnalysisLimitKinds.Excluded, $"paths.exclude removed {excludedCount} of {files.Count} changed file(s) from the checks; the secret scan and ingested scanner results still read them.", excludedCount);

        return context with
        {
            ChangedFiles = kept,
            UnifiedDiff = filteredDiff,
            ChangedFilesBeforeExclusion = context.ChangedFilesBeforeExclusion ?? files,
            UnifiedDiffBeforeExclusion = context.UnifiedDiffBeforeExclusion ?? diff
        };
    }

    /// <summary>
    /// The skipped files (binary, over the size limit and the rest that <see cref="DiffService.Filter"/> leaves out) without those that match
    /// <paramref name="globs"/>, so a file that <c>paths.exclude</c> removes is not named anywhere in the report. The list itself is returned when nothing matches.
    /// </summary>
    public static IReadOnlyList<ReviewSkippedFile> RemoveExcluded(IReadOnlyList<ReviewSkippedFile> skipped, IReadOnlyList<string> globs)
    {
        if (globs.Count == 0 || skipped.Count == 0)
            return skipped;
        var kept = skipped.Where(f => !IsExcluded(globs, f.Path)).ToList();
        return kept.Count == skipped.Count ? skipped : kept;
    }

    /// <summary>
    /// Cleans a glob list read from the policy: blank entries are dropped, a glob over <see cref="CustomRuleLimits.MaxGlobLength"/> characters is ignored
    /// and reported, and entries past <see cref="MaxGlobs"/> are ignored and reported. <paramref name="key"/> names the policy key in the warnings.
    /// </summary>
    public static IReadOnlyList<string> CleanGlobs(IEnumerable<string> raw, string key, List<string> warnings)
    {
        var result = new List<string>();
        foreach (var item in raw)
        {
            var glob = item.Trim();
            if (glob.Length == 0)
                continue;
            if (result.Count >= MaxGlobs)
            {
                warnings.Add($"{key}: more than {MaxGlobs} globs; the globs from number {MaxGlobs + 1} onward are ignored");
                break;
            }
            if (glob.Length > CustomRuleLimits.MaxGlobLength)
            {
                warnings.Add($"{key}: a glob longer than {CustomRuleLimits.MaxGlobLength} characters is ignored");
                continue;
            }
            result.Add(glob);
        }
        return result;
    }
}
