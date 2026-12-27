using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Shared utilities for diff-based dimension analysis.
/// </summary>
internal static class DiffAnalysisHelpers
{
    // Backslashes as slashes, for the PR risk dimensions that group by folder. Spaces are kept: a space at either end is part of a name git writes,
    // as in the diff readers and the changed-file list.
    internal static string NormalizePath(string path) => path.Replace('\\', '/');

    // A path prefix from the policy (criticalPathPrefixes, watchPathPrefixes, warnIfDeletesUnderPaths), with backslashes as slashes and the spaces
    // at its ends trimmed, so a prefix written in quotes with spaces around it still matches. A prefix is a policy value, not a file name.
    internal static string NormalizePrefix(string prefix) => prefix.Replace('\\', '/').Trim();

    internal static bool MatchesAnyIndicator(string path, IReadOnlyList<string> indicators)
    {
        var n = NormalizePath(path).ToLowerInvariant();
        foreach (var indicator in indicators)
        {
            var i = (indicator ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(i))
                continue;
            if (n.Contains(i))
                return true;
        }
        return false;
    }

    internal static bool MatchesAnyPrefix(string path, IReadOnlyList<string> prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (PathPrefix.Matches(path, NormalizePrefix(prefix)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when the diff takes a file away from <paramref name="pathPrefix"/>: it deletes a file there (<c>deleted file mode</c>, or <c>+++ /dev/null</c>),
    /// or renames a file from there to a path outside it. <paramref name="headers"/> are the file headers of the diff, read once by
    /// <see cref="ChangeWalkthroughBuilder.ReadHeaders"/> and shared by every prefix, so a modified file with removed lines does not count, and nor does
    /// a rename that keeps the file under the prefix (the file still exists there).
    /// </summary>
    internal static bool HasDeletesUnderPath(ChangeWalkthroughBuilder.DiffHeaders headers, string pathPrefix)
    {
        var prefix = NormalizePrefix(pathPrefix).TrimEnd('/');
        if (prefix.Length == 0)
            return false;
        if (headers.Deleted.Any(p => PathPrefix.Matches(p, prefix)))
            return true;
        return headers.Renamed.Any(r => MovesOutOf(r.From, r.To, prefix));
    }

    /// <summary>
    /// True when a rename from <paramref name="from"/> under <paramref name="prefix"/> takes the file out of it. The old path is matched to the
    /// prefix ignoring letter case, as every prefix is, but the new path stays under it only when it keeps the same letters exactly: the old path's
    /// own spelling of the prefix, or the prefix as the policy writes it. Git and the file systems of most build machines tell letter case apart,
    /// so a case-only move such as <c>config/rules/x.yml</c> to <c>Config/Rules/x.yml</c> leaves <c>config/rules/</c> without the file and counts
    /// as a move out.
    /// </summary>
    internal static bool MovesOutOf(string from, string to, string prefix)
    {
        if (!PathPrefix.Matches(from, prefix))
            return false;
        return !IsUnderExactly(to, from[..prefix.Length]) && !IsUnderExactly(to, prefix);
    }

    // True when the path equals the prefix or lies beneath it, with the same letter case.
    private static bool IsUnderExactly(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.Ordinal) && (path.Length == prefix.Length || path[prefix.Length] == '/');

    // Extensions of files that are never counted as source, the parts of a path that mark a test, and the extensions of source files.
    private static readonly string[] NonSourceExtensions = [".md", ".json", ".yml", ".yaml", ".txt"];
    private static readonly string[] TestPathMarkers = ["/test/", "/tests/", "__tests__", ".test.", ".spec."];
    private static readonly string[] SourceExtensions = [".cs", ".ts", ".tsx", ".js", ".jsx", ".py", ".java"];

    internal static bool IsLikelySourcePath(string path)
    {
        var n = NormalizePath(path).ToLowerInvariant();
        if (EndsWithAny(n, NonSourceExtensions) || TestPathMarkers.Any(n.Contains))
            return false;
        return EndsWithAny(n, SourceExtensions);
    }

    private static bool EndsWithAny(string path, string[] suffixes) => suffixes.Any(path.EndsWith);

    internal static int CountMatches(string input, string pattern) =>
        Regex.Matches(input, pattern, RegexOptions.IgnoreCase).Count;

    internal static double NormalizeToUnit(int value, int threshold)
    {
        var safeThreshold = threshold <= 0 ? 1 : threshold;
        var ratio = (double)value / safeThreshold;
        return Math.Clamp(ratio, 0.0, 1.0);
    }

    internal static DimensionSeverityLevel DeriveLevel(double rawScore) =>
        rawScore switch
        {
            >= 0.8 => DimensionSeverityLevel.Critical,
            >= 0.6 => DimensionSeverityLevel.High,
            >= 0.3 => DimensionSeverityLevel.Medium,
            _ => DimensionSeverityLevel.Low
        };
}
