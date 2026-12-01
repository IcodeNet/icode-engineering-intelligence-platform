using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>One line to match and its 1-based number in the new file.</summary>
public readonly record struct ScanLine(int Number, string Text);

/// <summary>Added lines per file (new-file line numbers) and the files in diff order.</summary>
public sealed class AddedLines
{
    public Dictionary<string, List<ScanLine>> ByFile { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Order { get; } = [];
}

/// <summary>
/// Reads the added lines of a unified diff with their line numbers in the new file, the file at the pull request head.
/// Hunk headers give the new-file start and the line counts, so a content line that begins with <c>++</c> or <c>--</c> is not
/// mistaken for a file header, context lines advance the number, and a <c>\ No newline at end of file</c> marker is skipped.
/// A trailing <c>\r</c> is dropped from each added line. Deleted files (<c>+++ /dev/null</c>) have no added lines.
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

        foreach (var raw in diff.Split('\n'))
        {
            if (oldRemaining > 0 || newRemaining > 0)
            {
                if (raw.StartsWith('+'))
                {
                    if (file != null)
                        Add(result, file, newLine, raw[1..].TrimEnd('\r'));
                    newLine++;
                    newRemaining--;
                }
                else if (raw.StartsWith('-'))
                {
                    oldRemaining--;
                }
                else if (!raw.StartsWith('\\'))
                {
                    newLine++;
                    newRemaining--;
                    oldRemaining--;
                }
                continue;
            }

            if (raw.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                file = null;
            }
            else if (raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                file = ParseFileHeader(raw[4..]);
            }
            else if (HunkHeader.Match(raw) is { Success: true } m)
            {
                oldRemaining = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 1;
                newLine = int.Parse(m.Groups[2].Value);
                newRemaining = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 1;
            }
        }
        return result;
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
