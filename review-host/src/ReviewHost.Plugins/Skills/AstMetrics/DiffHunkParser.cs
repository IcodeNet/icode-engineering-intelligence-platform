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
    /// Returns a map of file path to list of changed line ranges (in the new file).
    /// </summary>
    public static Dictionary<string, List<ChangedRange>> Parse(string? unifiedDiff)
    {
        var result = new Dictionary<string, List<ChangedRange>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(unifiedDiff))
            return result;

        string currentFile = "";
        int newLineNum = 0;
        int hunkEndLine = 0;

        foreach (var line in unifiedDiff.Split('\n'))
        {
            if (line.StartsWith("+++ "))
            {
                var path = line.Length > 4 ? line[4..].Trim() : "";
                currentFile = path.StartsWith("b/") ? path[2..] : path;
                continue;
            }

            if (line.StartsWith("@@ "))
            {
                var match = Regex.Match(line, @"@@\s+-?\d+,?\d*\s+\+(\d+),?(\d*)\s+@@");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var start))
                {
                    newLineNum = start;
                    var count = match.Groups[2].Success && int.TryParse(match.Groups[2].Value, out var c) ? c : 1;
                    hunkEndLine = start + count - 1;

                    if (!string.IsNullOrEmpty(currentFile) && !currentFile.Contains("/dev/null"))
                    {
                        if (!result.ContainsKey(currentFile))
                            result[currentFile] = new List<ChangedRange>();
                        result[currentFile].Add(new ChangedRange(start, hunkEndLine));
                    }
                }
                continue;
            }

            if (line.StartsWith(' ') || line.StartsWith('+'))
                newLineNum++;
        }

        return result;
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
