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

    /// <summary>One file section of a unified diff, from its first header line to the line before the next section.</summary>
    private sealed class FileSection(int start)
    {
        public int Start { get; } = start;
        public bool HasNewHeader { get; set; }
        public string? NewPath { get; set; }
        public string? OldPath { get; set; }
        public string? GitHeaderPath { get; set; }

        /// <summary>The path the section is about: the new path, or the old path of a deleted file, or the path of the <c>diff --git</c> line (a mode change or a binary file has no other).</summary>
        public string? Path => NewPath ?? OldPath ?? GitHeaderPath;
    }

    /// <summary>
    /// Returns <paramref name="diff"/> without the file sections for which <paramref name="isExcluded"/> returns true for the file's path
    /// (the new path, or the old path of a deleted file). A section starts at a <c>diff --git</c> line, or at a <c>---</c> or <c>+++</c> header
    /// outside a hunk when the section before it already has its <c>+++</c> header, and ends before the next one; hunks are followed by their line counts,
    /// as in <see cref="ParseAddedLines"/>, so a content line that looks like a header does not start a section. Lines before the first section are kept.
    /// The same string is returned when no section is removed, and null when nothing but blank lines is left. A section whose path cannot be read is kept.
    /// A C-quoted path in a header is matched by its unquoted path.
    /// </summary>
    public static string? RemoveFiles(string? diff, Func<string, bool> isExcluded)
    {
        if (string.IsNullOrEmpty(diff))
            return diff;

        var endsWithNewline = diff.EndsWith('\n');
        var lines = diff.Split('\n').ToList();
        if (endsWithNewline)
            lines.RemoveAt(lines.Count - 1);

        var sections = new List<FileSection>();
        FileSection? current = null;
        var oldRemaining = 0;
        var newRemaining = 0;

        FileSection Begin(int index)
        {
            var created = new FileSection(index);
            sections.Add(created);
            return created;
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            if ((oldRemaining > 0 || newRemaining > 0)
                && (raw.StartsWith("diff --git ", StringComparison.Ordinal) || HunkHeader.IsMatch(raw)))
            {
                oldRemaining = 0;
                newRemaining = 0;
            }

            if (raw.StartsWith('\\'))
                continue;

            if (oldRemaining > 0 || newRemaining > 0)
            {
                if (raw.StartsWith('+'))
                    newRemaining--;
                else if (raw.StartsWith('-'))
                    oldRemaining--;
                else
                {
                    newRemaining--;
                    oldRemaining--;
                }
                continue;
            }

            if (raw.StartsWith("diff --git ", StringComparison.Ordinal)
                || raw.StartsWith("diff --cc ", StringComparison.Ordinal)
                || raw.StartsWith("diff --combined ", StringComparison.Ordinal))
            {
                current = Begin(i);
                var rest = raw[(raw.IndexOf(' ', 5) + 1)..];
                if (raw.StartsWith("diff --git ", StringComparison.Ordinal))
                    current.GitHeaderPath = GitHeaderNewPath(rest);
            }
            else if (raw.StartsWith("--- ", StringComparison.Ordinal))
            {
                if (current == null || current.HasNewHeader)
                    current = Begin(i);
                current.OldPath = ParseFileHeader(raw[4..], "a/", unquote: true);
            }
            else if (raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                if (current == null || current.HasNewHeader)
                    current = Begin(i);
                current.HasNewHeader = true;
                current.NewPath = ParseFileHeader(raw[4..], unquote: true);
            }
            else if (raw.StartsWith("rename to ", StringComparison.Ordinal))
            {
                current ??= Begin(i);
                var renamed = GitQuotedPath.Unquote(raw["rename to ".Length..].Trim());
                if (renamed.Length > 0)
                    current.NewPath = NormalisePath(renamed);
            }
            else if (HunkHeader.Match(raw) is { Success: true } m)
            {
                oldRemaining = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 1;
                newRemaining = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 1;
            }
        }

        var dropped = sections.Where(section => section.Path is { } path && isExcluded(path)).ToHashSet();
        if (dropped.Count == 0)
            return diff;

        var kept = new List<string>();
        kept.AddRange(lines.Take(sections[0].Start));
        for (var n = 0; n < sections.Count; n++)
        {
            if (dropped.Contains(sections[n]))
                continue;
            var end = n + 1 < sections.Count ? sections[n + 1].Start : lines.Count;
            kept.AddRange(lines.Skip(sections[n].Start).Take(end - sections[n].Start));
        }

        if (kept.All(string.IsNullOrWhiteSpace))
            return null;
        return string.Join('\n', kept) + (endsWithNewline ? "\n" : "");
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

    // The new path of the rest of a "diff --git" line: the text after the last " b/", or the second of two C-quoted paths, unquoted.
    private static string? GitHeaderNewPath(string rest)
    {
        if (rest.StartsWith('"'))
        {
            var end = GitQuotedPath.QuotedEnd(rest, 0);
            if (end < 0 || end + 2 >= rest.Length || rest[end + 1] != ' ')
                return null;
            var right = GitQuotedPath.Unquote(rest[(end + 2)..]);
            return right.StartsWith("b/", StringComparison.Ordinal) ? NormalisePath(right[2..]) : null;
        }
        var split = rest.LastIndexOf(" b/", StringComparison.Ordinal);
        return split >= 0 ? NormalisePath(rest[(split + 3)..]) : null;
    }

    // With unquote, a C-quoted path is unquoted (escapes and octal bytes); otherwise only its quotes go.
    private static string? ParseFileHeader(string header, string stripPrefix = "b/", bool unquote = false)
    {
        var path = header.Trim();
        var tab = path.IndexOf('\t');
        if (tab >= 0)
            path = path[..tab];
        if (unquote)
            path = GitQuotedPath.Unquote(path);
        else if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
            path = path[1..^1];
        if (path == "/dev/null")
            return null;
        if (path.StartsWith(stripPrefix, StringComparison.Ordinal))
            path = path[stripPrefix.Length..];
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
