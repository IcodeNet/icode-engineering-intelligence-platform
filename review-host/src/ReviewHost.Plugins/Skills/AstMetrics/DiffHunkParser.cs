
namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Parses unified diff to extract changed line ranges per file.
/// Used to identify which functions were touched in a PR.
/// </summary>
internal static class DiffHunkParser
{
    public readonly record struct ChangedRange(int StartLine, int EndLine);

    /// <summary>
    /// Returns a map of file path to list of changed line ranges (in the new file): the new-file range of each hunk. A file is keyed by its
    /// <c>+++</c> header as <see cref="ReviewHost.Core.UnifiedDiffLines"/> keys it (<see cref="ReviewHost.Skills.Dimensions.DiffLineWalker"/>), so a name
    /// that git writes in quotes is decoded, and one that is not valid UTF-8 keeps the quoted text as its key. Names are compared exactly (ordinal),
    /// so two files whose names differ only in letter case keep their own ranges, and hunk counts are followed, so an added line whose text starts
    /// with <c>++ </c> is not taken for a header.
    /// </summary>
    public static Dictionary<string, List<ChangedRange>> Parse(string? unifiedDiff)
    {
        var result = new Dictionary<string, List<ChangedRange>>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(unifiedDiff))
            return result;

        var walker = new ReviewHost.Skills.Dimensions.DiffLineWalker();
        foreach (var line in unifiedDiff.Split('\n'))
        {
            if (walker.Read(line) == ReviewHost.Skills.Dimensions.DiffLineKind.HunkHeader && walker.HunkNewCount is { } count)
                AddHunk(result, walker.File, walker.Line, count);
        }
        return result;
    }

    // Adds the new-file range of a hunk to its file; a hunk before any file header, or of a deleted file, has no file.
    private static void AddHunk(Dictionary<string, List<ChangedRange>> result, string file, int start, int count)
    {
        if (string.IsNullOrEmpty(file))
            return;
        if (!result.TryGetValue(file, out var ranges))
        {
            ranges = [];
            result[file] = ranges;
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
