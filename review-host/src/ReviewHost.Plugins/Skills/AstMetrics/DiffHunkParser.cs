using System.Text.RegularExpressions;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Parses unified diff to extract changed line ranges per file.
/// Used to identify which functions were touched in a PR.
/// </summary>
internal static class DiffHunkParser
{
    public readonly record struct ChangedRange(int StartLine, int EndLine);

    /// <summary>
    /// Returns a map of file path to list of changed line ranges (in the new file). A file is keyed by its <c>+++</c> header as
    /// <see cref="ReviewHost.Core.UnifiedDiffLines"/> keys it (<see cref="ReviewHost.Core.GitQuotedPath.NewHeaderPath"/>), so a name that git writes
    /// in quotes is decoded, and one that is not valid UTF-8 keeps the quoted text as its key.
    /// </summary>
    public static Dictionary<string, List<ChangedRange>> Parse(string? unifiedDiff)
    {
        var result = new Dictionary<string, List<ChangedRange>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(unifiedDiff))
            return result;

        var currentFile = "";
        foreach (var line in unifiedDiff.Split('\n'))
        {
            // The comparisons are the culture-aware ones the parser has always used, so every line is sorted as before.
            if (line.StartsWith("+++ "))
                currentFile = ReviewHost.Core.GitQuotedPath.NewHeaderPath(line[4..]) ?? "";
            else if (line.StartsWith("@@ "))
                AddHunk(result, currentFile, line);
        }
        return result;
    }

    private static readonly Regex HunkHeader = new(@"@@\s+-?\d+,?\d*\s+\+(\d+),?(\d*)\s+@@", RegexOptions.CultureInvariant);

    // Adds the new-file range of a hunk header to its file. A header that does not read gives nothing; a missing count is 1. A path that holds
    // "/dev/null" is left out, as before.
    private static void AddHunk(Dictionary<string, List<ChangedRange>> result, string currentFile, string line)
    {
        var match = HunkHeader.Match(line);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var start))
            return;
        var count = int.TryParse(match.Groups[2].Value, out var c) ? c : 1;
        if (string.IsNullOrEmpty(currentFile) || currentFile.Contains("/dev/null"))
            return;
        if (!result.TryGetValue(currentFile, out var ranges))
        {
            ranges = [];
            result[currentFile] = ranges;
        }
        ranges.Add(new ChangedRange(start, start + count - 1));
    }

    /// <summary>
    /// Checks whether a function (by its start/end lines) overlaps any changed range.
    /// </summary>
    public static bool IsTouched(int funcStartLine, int funcEndLine, IReadOnlyList<ChangedRange> changedRanges)
    {
        foreach (var range in changedRanges)
        {
            if (funcStartLine <= range.EndLine && funcEndLine >= range.StartLine)
                return true;
        }
        return false;
    }
}
