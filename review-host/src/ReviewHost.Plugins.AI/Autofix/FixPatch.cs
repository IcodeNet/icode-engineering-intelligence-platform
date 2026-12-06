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

    private static readonly Regex HunkHeader = new(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static FixPatchParse Parse(string patch)
    {
        var lines = FixPromptBuilder.SplitLines(patch);
        var files = new List<FixFilePatch>();
        FixPatchParse Fail(string reason, string detail) => new(files, reason, detail);

        // A symbolic link or a binary patch is named for what it is, wherever its header line stands.
        if (lines.Any(l => ModePrefixes.Any(prefix => l.StartsWith(prefix, StringComparison.Ordinal)) && l.EndsWith("120000", StringComparison.Ordinal)))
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
                var header = HunkHeader.Match(lines[i]);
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
    /// and must not overlap. No fuzz and no whitespace fix-up. Returns null when the patch does not apply. Line breaks are compared after <c>\r\n</c> is normalised.
    /// </summary>
    public static string? Apply(string content, IReadOnlyList<FixHunk> hunks)
    {
        var normalised = content.Replace("\r\n", "\n");
        var finalNewline = normalised.Length == 0 || normalised.EndsWith('\n');
        var lines = FixPromptBuilder.SplitLines(normalised);
        var output = new List<string>();
        var cursor = 0;
        bool? newFinalNewline = null;

        foreach (var hunk in hunks)
        {
            var index = hunk.OldCount == 0 ? hunk.OldStart : hunk.OldStart - 1;
            if (index < cursor || index > lines.Count)
                return null;
            output.AddRange(lines.Skip(cursor).Take(index - cursor));
            FixHunkLine? lastNew = null;
            var oldMarker = false;
            foreach (var line in hunk.Lines)
            {
                if (line.Kind != '+')
                {
                    if (index >= lines.Count || !string.Equals(lines[index], line.Text, StringComparison.Ordinal))
                        return null;
                    oldMarker |= line.NoNewline;
                    if (line.NoNewline && (index != lines.Count - 1 || finalNewline))
                        return null;
                    index++;
                }
                if (line.Kind != '-')
                {
                    output.Add(line.Text);
                    lastNew = line;
                }
            }
            if (index == lines.Count && hunk.OldCount > 0 && !finalNewline && !oldMarker)
                return null;
            cursor = index;
            newFinalNewline = cursor == lines.Count ? !(lastNew?.NoNewline ?? !finalNewline) : null;
        }

        output.AddRange(lines.Skip(cursor));
        var result = string.Join("\n", output);
        var endsWithNewline = cursor == lines.Count && newFinalNewline.HasValue ? newFinalNewline.Value : finalNewline;
        return output.Count > 0 && endsWithNewline ? result + "\n" : result;
    }

    private static string HeaderPath(string line)
    {
        var path = line[4..];
        var tab = path.IndexOf('\t');
        return tab >= 0 ? path[..tab] : path.TrimEnd();
    }

    private static string StripPrefix(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;

    private static int Number(Group group) =>
        int.TryParse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1;
}
