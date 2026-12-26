using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Shared utilities for diff-based dimension analysis.
/// </summary>
internal static class DiffAnalysisHelpers
{
    internal static string NormalizePath(string path) => path.Replace('\\', '/').Trim();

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
            if (PathPrefix.Matches(path, NormalizePath(prefix)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when the diff takes a file away from <paramref name="pathPrefix"/>: it deletes a file there (<c>deleted file mode</c>, or <c>+++ /dev/null</c>),
    /// or renames a file from there to a path outside it. Only file headers are read, so a modified file with removed lines does not count, and nor does
    /// a rename that keeps the file under the prefix (the file still exists there).
    /// </summary>
    internal static bool HasDeletesUnderPath(string? unifiedDiff, string pathPrefix)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
            return false;
        var prefix = NormalizePath(pathPrefix).TrimEnd('/');
        if (prefix.Length == 0)
            return false;
        var headers = ChangeWalkthroughBuilder.ReadHeaders(unifiedDiff);
        if (headers.Deleted.Any(p => PathPrefix.Matches(p, prefix)))
            return true;
        return headers.Renamed.Any(r => PathPrefix.Matches(r.From, prefix) && !PathPrefix.Matches(r.To, prefix));
    }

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
