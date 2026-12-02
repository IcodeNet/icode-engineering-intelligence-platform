using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>One line to match and its 1-based number in the new file.</summary>
public readonly record struct ScanLine(int Number, string Text);

/// <summary>A range of new-file line numbers, both ends included.</summary>
public readonly record struct LineRange(int Start, int End);

/// <summary>Added lines per file (new-file line numbers) and the files in diff order.</summary>
public sealed class AddedLines
{
    public Dictionary<string, List<ScanLine>> ByFile { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Order { get; } = [];

    /// <summary>Every file the diff names with a <c>+++</c> header or a <c>rename to</c> header, deleted files excluded, whether or not it has a hunk.</summary>
    public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The new-file line range of each hunk (context lines included) per file. A hunk that adds no new-file line has no range.</summary>
    public Dictionary<string, List<LineRange>> Hunks { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Files whose diff the parser could not follow: an added line outside a hunk, a hunk whose counts do not match its lines,
    /// a truncated diff, or a combined diff. Added lines of these files may be missing from <see cref="ByFile"/>, so a caller that
    /// must not miss one reads the whole file.
    /// </summary>
    public HashSet<string> UnparsedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per file, the number of the last line of the new file when the diff marks that line with <c>\ No newline at end of file</c>,
    /// so the file at the pull request head ends without a final line break. Files whose new side ends with a line break have no entry.
    /// </summary>
    public Dictionary<string, int> NoFinalNewline { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Reads the added lines of a unified diff with their line numbers in the new file, the file at the pull request head.
/// Hunk headers give the new-file start and the line counts, so a content line that begins with <c>++</c> or <c>--</c> is not
/// mistaken for a file header, context lines advance the number, and a <c>\ No newline at end of file</c> marker on the new side is recorded in <see cref="AddedLines.NoFinalNewline"/>.
/// A trailing <c>\r</c> is dropped from each added line. Input the parser cannot follow is reported in <see cref="AddedLines.UnparsedFiles"/>. Deleted files (<c>+++ /dev/null</c>) have no added lines.
/// </summary>
public static class UnifiedDiffLines
{
    private static readonly Regex HunkHeader = new(
        @"^@@ -\d{1,9}(?:,(\d{1,9}))? \+(\d{1,9})(?:,(\d{1,9}))? @@",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    public static AddedLines ParseAddedLines(string? diff)
    {
        var result = new AddedLines();
        if (string.IsNullOrEmpty(diff))
            return result;

        string? file = null;
        var oldRemaining = 0;
        var newRemaining = 0;
        var newLine = 0;
        // Whether the last hunk line read belongs to the new side (an added or a context line), which a "\ No newline" marker then describes.
        var lastOnNewSide = false;

        foreach (var raw in diff.Split('\n'))
        {
            if ((oldRemaining > 0 || newRemaining > 0)
                && (raw.StartsWith("diff --git ", StringComparison.Ordinal) || HunkHeader.IsMatch(raw)))
            {
                // The counts promised more lines than the hunk holds, so a header sits where a content line should be.
                if (file != null)
                    result.UnparsedFiles.Add(file);
                oldRemaining = 0;
                newRemaining = 0;
            }

            // The marker follows the last line of a side, usually after the hunk counts are spent, so it is read before the hunk lines.
            if (raw.StartsWith('\\'))
            {
                if (file != null && lastOnNewSide && newLine > 0)
                    result.NoFinalNewline[file] = newLine - 1;
                continue;
            }

            if (oldRemaining > 0 || newRemaining > 0)
            {
                if (raw.StartsWith('+'))
                {
                    if (file != null)
                        Add(result, file, newLine, raw[1..].TrimEnd('\r'));
                    newLine++;
                    newRemaining--;
                    lastOnNewSide = true;
                }
                else if (raw.StartsWith('-'))
                {
                    oldRemaining--;
                    lastOnNewSide = false;
                }
                else
                {
                    newLine++;
                    newRemaining--;
                    oldRemaining--;
                    lastOnNewSide = true;
                }
                continue;
            }

            if (raw.StartsWith("diff --git ", StringComparison.Ordinal)
                || raw.StartsWith("diff --cc ", StringComparison.Ordinal)
                || raw.StartsWith("diff --combined ", StringComparison.Ordinal))
            {
                file = null;
                lastOnNewSide = false;
            }
            else if (raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                file = ParseFileHeader(raw[4..]);
                if (file != null)
                    result.Files.Add(file);
            }
            else if (raw.StartsWith("rename to ", StringComparison.Ordinal))
            {
                // A pure rename has no +++ header; its new path still counts as a file of the diff (file-level findings only, it has no hunk).
                var renamed = raw["rename to ".Length..].Trim();
                if (renamed.Length > 0 && renamed[0] != '"')
                    result.Files.Add(renamed);
            }
            else if (HunkHeader.Match(raw) is { Success: true } m)
            {
                oldRemaining = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 1;
                newLine = int.Parse(m.Groups[2].Value);
                newRemaining = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 1;
                lastOnNewSide = false;
                if (file != null && newRemaining > 0)
                    AddHunk(result, file, newLine, newLine + newRemaining - 1);
            }
            else if (file != null && (raw.StartsWith("@@@", StringComparison.Ordinal) || raw.StartsWith('+')))
            {
                // A combined-diff hunk, or an added line outside any hunk.
                result.UnparsedFiles.Add(file);
            }
        }

        // A diff cut off inside a hunk
        if ((oldRemaining > 0 || newRemaining > 0) && file != null)
            result.UnparsedFiles.Add(file);
        return result;
    }

    private static void AddHunk(AddedLines result, string file, int start, int end)
    {
        if (!result.Hunks.TryGetValue(file, out var list))
        {
            list = [];
            result.Hunks[file] = list;
        }
        list.Add(new LineRange(start, end));
    }

    private static void Add(AddedLines result, string file, int number, string text)
    {
        if (!result.ByFile.TryGetValue(file, out var list))
        {
            list = [];
            result.ByFile[file] = list;
            result.Order.Add(file);
        }
        list.Add(new ScanLine(number, text));
    }

    private static string? ParseFileHeader(string header)
    {
        var path = header.Trim();
        var tab = path.IndexOf('\t');
        if (tab >= 0)
            path = path[..tab];
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
            path = path[1..^1];
        if (path == "/dev/null")
            return null;
        if (path.StartsWith("b/", StringComparison.Ordinal))
            path = path[2..];
        path = NormalisePath(path);
        return path.Length == 0 ? null : path;
    }

    private static string NormalisePath(string path)
    {
        var p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p;
    }
}
