using System.Text.RegularExpressions;
using ReviewHost.Contracts;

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
        var n = NormalizePath(path);
        foreach (var prefix in prefixes)
        {
            var p = NormalizePath(prefix).TrimEnd('/');
            if (string.IsNullOrEmpty(p))
                continue;
            if (n.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsLikelySourcePath(string path)
    {
        var n = NormalizePath(path).ToLowerInvariant();
        if (n.EndsWith(".md") || n.EndsWith(".json") || n.EndsWith(".yml") || n.EndsWith(".yaml") || n.EndsWith(".txt"))
            return false;
        if (n.Contains("/test/") || n.Contains("/tests/") || n.Contains("__tests__") || n.Contains(".test.") || n.Contains(".spec."))
            return false;
        return n.EndsWith(".cs") || n.EndsWith(".ts") || n.EndsWith(".tsx") || n.EndsWith(".js") || n.EndsWith(".jsx") || n.EndsWith(".py") || n.EndsWith(".java");
    }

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
