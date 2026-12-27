using System.Globalization;
using System.Text.RegularExpressions;

namespace ReviewHost.Plugins.Autofix;

/// <summary>One line of a hunk: <c>' '</c> context, <c>'-'</c> removed or <c>'+'</c> added, and whether a "No newline at end of file" marker follows it.</summary>
internal readonly record struct FixHunkLine(char Kind, string Text, bool NoNewline);

internal sealed record FixHunk(int OldStart, int OldCount, IReadOnlyList<FixHunkLine> Lines);

internal sealed record FixFilePatch(string Path, IReadOnlyList<FixHunk> Hunks);

/// <summary>The files of a parsed patch, or the reason it was refused and a short detail written by EIP.</summary>
internal sealed record FixPatchParse(IReadOnlyList<FixFilePatch> Files, string? Reason, string? Detail);

/// <summary>A strict reader and applier of unified diffs that only modify text files. It never runs <c>git</c> or any other program.</summary>
internal static class FixPatch
{
    private static readonly string[] ModePrefixes = ["old mode ", "new mode ", "new file mode ", "deleted file mode "];

    // A link mode at the end of a mode or index line, with optional leading zeros and plus sign ("120000", "0120000", "+120000") and trailing white space.
    private static readonly Regex LinkMode = new(@"\s\+?0*120000\s*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex HunkHeader = new(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static FixPatchParse Parse(string patch) => Parse(patch, HunkHeader.Match);

    /// <summary>
    /// Parses with <paramref name="matchHunkHeader"/> as the hunk header reader; tests pass a reader that times out. A regular expression that times out
    /// refuses the patch as <see cref="FixReasons.NoPatch"/> and is never thrown.
    /// </summary>
    internal static FixPatchParse Parse(string patch, Func<string, Match> matchHunkHeader)
    {
        try
        {
            return ParseCore(patch, matchHunkHeader);
        }
        catch (RegexMatchTimeoutException)
        {
            return new FixPatchParse(Array.Empty<FixFilePatch>(), FixReasons.NoPatch, "the hunk header check timed out");
        }
    }

    private static FixPatchParse ParseCore(string patch, Func<string, Match> matchHunkHeader)
    {
        var lines = FixPromptBuilder.SplitLines(patch);
        var files = new List<FixFilePatch>();
        FixPatchParse Fail(string reason, string detail) => new(files, reason, detail);

        // A symbolic link or a binary patch is named for what it is, wherever its header line stands.
        // An edit of an existing link carries its mode only on the index line ("index <a>..<b> 120000"); leading zeros, a plus sign, trailing white space and a
        // carriage return are ignored.
        // This reads only what the patch claims. The apply step checks the real file mode in the checkout before it writes.
        if (lines.Any(l => (ModePrefixes.Any(prefix => l.StartsWith(prefix, StringComparison.Ordinal)) || l.StartsWith("index ", StringComparison.Ordinal))
                && LinkMode.IsMatch(l)))
            return Fail(FixReasons.Symlink, "symbolic link");
        if (lines.Any(l => l.StartsWith("GIT binary patch", StringComparison.Ordinal) || l.StartsWith("Binary files ", StringComparison.Ordinal)))
            return Fail(FixReasons.Binary, "binary patch");

        var i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            if (line.Length == 0 || line.StartsWith("diff --git ", StringComparison.Ordinal) || line.StartsWith("index ", StringComparison.Ordinal))
            {
                i++;
                continue;
            }
            if (line.StartsWith("old mode ", StringComparison.Ordinal) || line.StartsWith("new mode ", StringComparison.Ordinal))
                return Fail(FixReasons.FileNotInPr, "mode change");
            if (line.StartsWith("new file mode ", StringComparison.Ordinal) || line.StartsWith("deleted file mode ", StringComparison.Ordinal)
                || line.StartsWith("rename ", StringComparison.Ordinal) || line.StartsWith("copy ", StringComparison.Ordinal)
                || line.StartsWith("similarity index ", StringComparison.Ordinal) || line.StartsWith("dissimilarity index ", StringComparison.Ordinal))
                return Fail(FixReasons.FileNotInPr, "adds, deletes, renames or copies a file");
            if (!line.StartsWith("--- ", StringComparison.Ordinal) || i + 1 >= lines.Count || !lines[i + 1].StartsWith("+++ ", StringComparison.Ordinal))
                return Fail(FixReasons.NoPatch, "not a unified diff");

            var oldPath = HeaderPath(line);
            var newPath = HeaderPath(lines[i + 1]);
            i += 2;
            if (oldPath == "/dev/null" || newPath == "/dev/null")
                return Fail(FixReasons.FileNotInPr, "adds or deletes a file");
            if (oldPath.StartsWith('"') || newPath.StartsWith('"'))
                return Fail(FixReasons.NoPatch, "quoted path");
            oldPath = StripPrefix(oldPath, "a/");
            newPath = StripPrefix(newPath, "b/");
            if (!string.Equals(oldPath, newPath, StringComparison.Ordinal))
                return Fail(FixReasons.FileNotInPr, "renames a file");
            if (files.Any(f => string.Equals(f.Path, newPath, StringComparison.Ordinal)))
                return Fail(FixReasons.NoPatch, "a file appears twice");

            var hunks = new List<FixHunk>();
            while (i < lines.Count && lines[i].StartsWith("@@", StringComparison.Ordinal))
            {
                var header = matchHunkHeader(lines[i]);
                if (!header.Success)
                    return Fail(FixReasons.NoPatch, "malformed hunk header");
                var oldStart = Number(header.Groups[1]);
                var oldCount = header.Groups[2].Success ? Number(header.Groups[2]) : 1;
                var newCount = header.Groups[4].Success ? Number(header.Groups[4]) : 1;
                if (oldStart < 0 || oldCount < 0 || newCount < 0)
                    return Fail(FixReasons.NoPatch, "malformed hunk header");
                i++;

                var body = new List<FixHunkLine>();
                int seenOld = 0, seenNew = 0;
                while (i < lines.Count && (seenOld < oldCount || seenNew < newCount))
                {
                    var text = lines[i];
                    var kind = text.Length == 0 ? ' ' : text[0];
                    if (kind is not (' ' or '-' or '+'))
                        return Fail(FixReasons.NoPatch, "hunk line counts do not match the header");
                    body.Add(new FixHunkLine(kind, text.Length == 0 ? "" : text[1..], false));
                    if (kind != '+')
                        seenOld++;
                    if (kind != '-')
                        seenNew++;
                    i++;
                    if (i < lines.Count && lines[i].StartsWith('\\'))
                    {
                        body[^1] = body[^1] with { NoNewline = true };
                        i++;
                    }
                }
                if (seenOld != oldCount || seenNew != newCount)
                    return Fail(FixReasons.NoPatch, "hunk line counts do not match the header");
                hunks.Add(new FixHunk(oldStart, oldCount, body));
            }
            if (hunks.Count == 0)
                return Fail(FixReasons.NoPatch, "a file has no hunk");
            files.Add(new FixFilePatch(newPath, hunks));
        }

        return files.Count == 0 ? Fail(FixReasons.NoPatch, "empty patch") : new FixPatchParse(files, null, null);
    }

    /// <summary>
    /// Applies the hunks to <paramref name="content"/> exactly: every context and removed line must equal the line at its number, hunks must be in order
    /// and must not overlap, and a "No newline at end of file" marker must stand exactly where the file has no final line break. No fuzz and no whitespace
    /// fix-up. Every unchanged line keeps its own line ending (<c>\n</c> or <c>\r\n</c>); an added line takes the ending of the file's first line.
    /// Returns null when the patch does not apply.
    /// </summary>
    public static string? Apply(string content, IReadOnlyList<FixHunk> hunks)
    {
        var lines = SplitKeepingEndings(content);
        var eol = lines.Count > 0 && lines[0].End == "\r\n" ? "\r\n" : "\n";
        var output = new List<(string Text, string End)>();
        var cursor = 0;

        foreach (var hunk in hunks)
        {
            var index = hunk.OldCount == 0 ? hunk.OldStart : hunk.OldStart - 1;
            if (index < cursor || index > lines.Count)
                return null;
            // An insertion after a last line that has no line break would have to change that line.
            if (hunk.OldCount == 0 && index == lines.Count && lines.Count > 0 && lines[^1].End.Length == 0)
                return null;
            output.AddRange(lines.Skip(cursor).Take(index - cursor));
            foreach (var line in hunk.Lines)
            {
                if (line.Kind == '+')
                {
                    output.Add((line.Text, line.NoNewline ? "" : eol));
                    continue;
                }
                if (index >= lines.Count || !string.Equals(lines[index].Text, line.Text, StringComparison.Ordinal) || line.NoNewline != (lines[index].End.Length == 0))
                    return null;
                if (line.Kind == ' ')
                    output.Add(lines[index]);
                index++;
            }
            cursor = index;
        }

        output.AddRange(lines.Skip(cursor));
        // Only the last line of a file can lack a line break.
        if (output.Take(Math.Max(0, output.Count - 1)).Any(line => line.End.Length == 0))
            return null;
        return string.Concat(output.Select(line => line.Text + line.End));
    }

    /// <summary>The lines of <paramref name="content"/>, each with its own ending: <c>\r\n</c>, <c>\n</c>, or empty for a last line without a line break.</summary>
    internal static List<(string Text, string End)> SplitKeepingEndings(string content)
    {
        var lines = new List<(string Text, string End)>();
        var start = 0;
        while (start < content.Length)
        {
            var newline = content.IndexOf('\n', start);
            if (newline < 0)
            {
                lines.Add((content[start..], ""));
                break;
            }
            var crlf = newline > start && content[newline - 1] == '\r';
            lines.Add((content[start..(crlf ? newline - 1 : newline)], crlf ? "\r\n" : "\n"));
            start = newline + 1;
        }
        return lines;
    }

    // The path of a "---" or "+++" line, prefix included. A quoted path is decoded as the diff reader decodes it (GitQuotedPath.HeaderPath); a name
    // that is not valid UTF-8 stays quoted, and is refused as a quoted path. Any other path ends at a tab, or is trimmed at its end.
    private static string HeaderPath(string line)
    {
        var path = line[4..];
        if (path.StartsWith('"'))
            return ReviewHost.Core.GitQuotedPath.HeaderPath(path, "") ?? path;
        var tab = path.IndexOf('\t');
        return tab >= 0 ? path[..tab] : path.TrimEnd();
    }

    private static string StripPrefix(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;

    private static int Number(Group group) =>
        int.TryParse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1;
}
