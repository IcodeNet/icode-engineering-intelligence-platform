using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>One line to match and its 1-based number in the new file.</summary>
public readonly record struct ScanLine(int Number, string Text);

/// <summary>A range of new-file line numbers, both ends included.</summary>
public readonly record struct LineRange(int Start, int End);

/// <summary>
/// Added lines per file (new-file line numbers) and the files in diff order. Paths are compared ignoring letter case unless the reader asks for another
/// comparer (<see cref="UnifiedDiffLines.ParseAddedLines(string?, StringComparer)"/>).
/// </summary>
public sealed class AddedLines
{
    /// <summary>Empty added lines whose paths are compared with <paramref name="pathComparer"/>, or ignoring letter case when it is null.</summary>
    public AddedLines(StringComparer? pathComparer = null)
    {
        var comparer = pathComparer ?? StringComparer.OrdinalIgnoreCase;
        ByFile = new(comparer);
        Files = new(comparer);
        Hunks = new(comparer);
        UnparsedFiles = new(comparer);
        NoFinalNewline = new(comparer);
    }

    public Dictionary<string, List<ScanLine>> ByFile { get; }
    public List<string> Order { get; } = [];

    /// <summary>Every file the diff names with a <c>+++</c> header or a <c>rename to</c> header, deleted files excluded, whether or not it has a hunk.</summary>
    public HashSet<string> Files { get; }

    /// <summary>The new-file line range of each hunk (context lines included) per file. A hunk that adds no new-file line has no range.</summary>
    public Dictionary<string, List<LineRange>> Hunks { get; }

    /// <summary>
    /// Files whose diff the parser could not follow: an added line outside a hunk, a hunk whose counts do not match its lines,
    /// a truncated diff, or a combined diff. Added lines of these files may be missing from <see cref="ByFile"/>, so a caller that
    /// must not miss one reads the whole file.
    /// </summary>
    public HashSet<string> UnparsedFiles { get; }

    /// <summary>
    /// Per file, the number of the last line of the new file when the diff marks that line with <c>\ No newline at end of file</c>,
    /// so the file at the pull request head ends without a final line break. Files whose new side ends with a line break have no entry.
    /// </summary>
    public Dictionary<string, int> NoFinalNewline { get; }

    /// <summary>
    /// For a path from a source that reads a backslash as <c>/</c>, such as a SARIF location: the added lines of <paramref name="path"/> together with
    /// those of every file whose name holds a backslash and reads as <paramref name="path"/> with backslashes as <c>/</c>
    /// (<see cref="GitQuotedPath.BackslashTwinsOf"/>), or null when none of them has added lines. The source cannot say which of these files it
    /// means, so their lines are combined: a line added in any of them counts, which may include a line of another file but never misses one.
    /// </summary>
    public List<ScanLine>? UnderNameOrSlashForm(string path)
    {
        ByFile.TryGetValue(path, out var own);
        var twins = GitQuotedPath.BackslashTwinsOf(ByFile.Keys, path);
        if (twins.Count == 0)
            return own;
        var combined = own == null ? new List<ScanLine>() : new List<ScanLine>(own);
        foreach (var twin in twins)
            combined.AddRange(ByFile[twin]);
        return combined;
    }
}

/// <summary>
/// Reads the added lines of a unified diff with their line numbers in the new file, the file at the pull request head.
/// Hunk headers give the new-file start and the line counts, so a content line that begins with <c>++</c> or <c>--</c> is not
/// mistaken for a file header, context lines advance the number, and a <c>\ No newline at end of file</c> marker on the new side is recorded in <see cref="AddedLines.NoFinalNewline"/>.
/// A trailing <c>\r</c> is dropped from each added line. Input the parser cannot follow is reported in <see cref="AddedLines.UnparsedFiles"/>. Deleted files (<c>+++ /dev/null</c>) have no added lines.
/// A path that git writes C-quoted (in double quotes, with C escapes and octal UTF-8 bytes) in a <c>+++</c> or <c>rename to</c> header is decoded by
/// <see cref="GitQuotedPath"/>, so the file is keyed by its real name, the name in the pull request's file list.
/// </summary>
public static class UnifiedDiffLines
{
    private static readonly Regex HunkHeader = new(
        @"^@@ -\d{1,9}(?:,(\d{1,9}))? \+(\d{1,9})(?:,(\d{1,9}))? @@",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    public static AddedLines ParseAddedLines(string? diff) => ParseAddedLines(diff, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <see cref="ParseAddedLines(string?)"/> with the paths compared by <paramref name="pathComparer"/>: <see cref="StringComparer.Ordinal"/> keeps
    /// <c>src/A.py</c> and <c>src/a.py</c>, two files on a case-sensitive file system, apart.
    /// </summary>
    public static AddedLines ParseAddedLines(string? diff, StringComparer pathComparer)
    {
        if (string.IsNullOrEmpty(diff))
            return new AddedLines(pathComparer);
        var reader = new AddedLinesReader(pathComparer);
        foreach (var raw in diff.Split('\n'))
            reader.Read(raw);
        return reader.End();
    }

    private static bool IsSectionStart(string raw) =>
        raw.StartsWith("diff --git ", StringComparison.Ordinal)
        || raw.StartsWith("diff --cc ", StringComparison.Ordinal)
        || raw.StartsWith("diff --combined ", StringComparison.Ordinal);

    /// <summary>The line counts left in the current hunk, from its header; while either is above zero, a line is a hunk line.</summary>
    private sealed class HunkCounter
    {
        private int _old;

        public int New { get; private set; }
        public bool Open => _old > 0 || New > 0;

        public void Close()
        {
            _old = 0;
            New = 0;
        }

        /// <summary>Starts a hunk from its header and returns its first new-file line number.</summary>
        public int Start(Match header)
        {
            _old = header.Groups[1].Success ? int.Parse(header.Groups[1].Value) : 1;
            New = header.Groups[3].Success ? int.Parse(header.Groups[3].Value) : 1;
            return int.Parse(header.Groups[2].Value);
        }

        /// <summary>Counts one hunk line, and returns true when it is on the new side (an added or a context line).</summary>
        public bool Count(string raw)
        {
            if (raw.StartsWith('-'))
            {
                _old--;
                return false;
            }
            New--;
            if (!raw.StartsWith('+'))
                _old--;
            return true;
        }

        /// <summary>True when the counts promised more lines than the hunk holds, so a header sits where a content line should be.</summary>
        public bool Interrupted(string raw) =>
            Open && (IsSectionStart(raw) || HunkHeader.IsMatch(raw));
    }

    /// <summary>Reads a diff one line at a time for <see cref="ParseAddedLines(string?)"/>.</summary>
    private sealed class AddedLinesReader
    {
        private readonly HunkCounter _hunk = new();
        private readonly AddedLines _result;
        private string? _file;
        private int _newLine;
        // Whether the last hunk line read belongs to the new side (an added or a context line), which a "\ No newline" marker then describes.
        private bool _lastOnNewSide;

        public AddedLinesReader(StringComparer pathComparer) => _result = new AddedLines(pathComparer);

        public void Read(string raw)
        {
            if (_hunk.Interrupted(raw))
            {
                MarkUnparsed();
                _hunk.Close();
            }
            // The marker follows the last line of a side, usually after the hunk counts are spent, so it is read before the hunk lines.
            if (raw.StartsWith('\\'))
                ReadNoNewlineMarker();
            else if (_hunk.Open)
                ReadHunkLine(raw);
            else
                ReadHeader(raw);
        }

        /// <summary>The result, with a diff cut off inside a hunk marked as not followed.</summary>
        public AddedLines End()
        {
            if (_hunk.Open)
                MarkUnparsed();
            return _result;
        }

        private void MarkUnparsed()
        {
            if (_file != null)
                _result.UnparsedFiles.Add(_file);
        }

        private void ReadNoNewlineMarker()
        {
            if (_file != null && _lastOnNewSide && _newLine > 0)
                _result.NoFinalNewline[_file] = _newLine - 1;
        }

        private void ReadHunkLine(string raw)
        {
            _lastOnNewSide = _hunk.Count(raw);
            if (!_lastOnNewSide)
                return;
            if (_file != null && raw.StartsWith('+'))
                Add(_result, _file, _newLine, raw[1..].TrimEnd('\r'));
            _newLine++;
        }

        private void ReadHeader(string raw)
        {
            if (IsSectionStart(raw))
            {
                _file = null;
                _lastOnNewSide = false;
                return;
            }
            if (raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                _file = ParseFileHeader(raw[4..]);
                AddFile(_file);
                return;
            }
            // A pure rename has no +++ header; its new path still counts as a file of the diff (file-level findings only, it has no hunk).
            if (raw.StartsWith("rename to ", StringComparison.Ordinal))
            {
                AddFile(RenamePath(raw["rename to ".Length..]));
                return;
            }
            if (HunkHeader.Match(raw) is { Success: true } m)
            {
                StartHunk(m);
                return;
            }
            // A combined-diff hunk, or an added line outside any hunk.
            if (_file != null && (raw.StartsWith("@@@", StringComparison.Ordinal) || raw.StartsWith('+')))
                _result.UnparsedFiles.Add(_file);
        }

        private void AddFile(string? file)
        {
            if (file != null)
                _result.Files.Add(file);
        }

        private void StartHunk(Match header)
        {
            _newLine = _hunk.Start(header);
            _lastOnNewSide = false;
            if (_file != null && _hunk.New > 0)
                AddHunk(_result, _file, _newLine, _newLine + _hunk.New - 1);
        }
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
    /// as in <see cref="ParseAddedLines(string?)"/>, so a content line that looks like a header does not start a section. Lines before the first section are kept.
    /// The same string is returned when no section is removed, and null when nothing but blank lines is left. A section whose path cannot be read is kept.
    /// A C-quoted path in a header is matched by its decoded path (<see cref="GitQuotedPath"/>).
    /// </summary>
    public static string? RemoveFiles(string? diff, Func<string, bool> isExcluded)
    {
        if (string.IsNullOrEmpty(diff))
            return diff;

        var endsWithNewline = diff.EndsWith('\n');
        var lines = diff.Split('\n').ToList();
        if (endsWithNewline)
            lines.RemoveAt(lines.Count - 1);

        var reader = new SectionReader();
        for (var i = 0; i < lines.Count; i++)
            reader.Read(i, lines[i]);

        var sections = reader.Sections;
        var dropped = sections.Where(section => section.Path is { } path && isExcluded(path)).ToHashSet();
        if (dropped.Count == 0)
            return diff;

        var kept = Keep(lines, sections, dropped);
        if (kept.All(string.IsNullOrWhiteSpace))
            return null;
        return string.Join('\n', kept) + (endsWithNewline ? "\n" : "");
    }

    // The lines before the first section, then every section that is not dropped.
    private static List<string> Keep(List<string> lines, List<FileSection> sections, HashSet<FileSection> dropped)
    {
        var kept = new List<string>();
        kept.AddRange(lines.Take(sections[0].Start));
        for (var n = 0; n < sections.Count; n++)
        {
            if (dropped.Contains(sections[n]))
                continue;
            var end = n + 1 < sections.Count ? sections[n + 1].Start : lines.Count;
            kept.AddRange(lines.Skip(sections[n].Start).Take(end - sections[n].Start));
        }
        return kept;
    }

    /// <summary>Reads a diff one line at a time for <see cref="RemoveFiles"/>, splitting it into file sections.</summary>
    private sealed class SectionReader
    {
        private readonly HunkCounter _hunk = new();
        private FileSection? _current;

        public List<FileSection> Sections { get; } = [];

        public void Read(int index, string raw)
        {
            if (_hunk.Interrupted(raw))
                _hunk.Close();
            if (raw.StartsWith('\\'))
                return;
            if (_hunk.Open)
                _hunk.Count(raw);
            else
                ReadHeader(index, raw);
        }

        private void ReadHeader(int index, string raw)
        {
            if (IsSectionStart(raw))
            {
                StartSection(index, raw);
                return;
            }
            if (raw.StartsWith("--- ", StringComparison.Ordinal))
            {
                ForFileHeader(index).OldPath = ParseFileHeader(raw[4..], "a/");
                return;
            }
            if (raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                ReadNewHeader(index, raw);
                return;
            }
            if (raw.StartsWith("rename to ", StringComparison.Ordinal) || raw.StartsWith("copy to ", StringComparison.Ordinal))
            {
                ReadTarget(index, raw);
                return;
            }
            if (HunkHeader.Match(raw) is { Success: true } m)
                _hunk.Start(m);
        }

        private void StartSection(int index, string raw)
        {
            _current = Begin(index);
            if (raw.StartsWith("diff --git ", StringComparison.Ordinal))
                _current.GitHeaderPath = GitHeaderNewPath(raw["diff --git ".Length..]);
        }

        private void ReadNewHeader(int index, string raw)
        {
            var section = ForFileHeader(index);
            section.HasNewHeader = true;
            section.NewPath = ParseFileHeader(raw[4..]);
        }

        // A "rename to" or "copy to" line names the new path exactly, so it wins over the split of the diff --git line.
        private void ReadTarget(int index, string raw)
        {
            var section = _current ??= Begin(index);
            if (RenamePath(raw[(raw.IndexOf(" to ", StringComparison.Ordinal) + 4)..]) is { } target)
                section.NewPath = target;
        }

        // A --- or +++ header starts a section when there is none yet or the current one already has its +++ header.
        private FileSection ForFileHeader(int index) =>
            _current == null || _current.HasNewHeader ? _current = Begin(index) : _current;

        private FileSection Begin(int index)
        {
            var created = new FileSection(index);
            Sections.Add(created);
            return created;
        }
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

    // The new path of the rest of a "diff --git" line; either side may be C-quoted (GitQuotedPath.GitHeaderPaths).
    private static string? GitHeaderNewPath(string rest) =>
        GitQuotedPath.GitHeaderPaths(rest).New is { } path && NormalisePath(path) is { Length: > 0 } normalised ? normalised : null;

    // The path of a "---" or "+++" header, C-quoted or not, decoded (GitQuotedPath.HeaderPath), without its a/ or b/ prefix.
    private static string? ParseFileHeader(string header, string stripPrefix = "b/") =>
        GitQuotedPath.HeaderPath(header, stripPrefix) is { } path && NormalisePath(path) is { Length: > 0 } normalised ? normalised : null;

    // The path of a "rename to" line, C-quoted or not, decoded (GitQuotedPath.LinePath).
    private static string? RenamePath(string text) =>
        GitQuotedPath.LinePath(text) is { } path && NormalisePath(path) is { Length: > 0 } normalised ? normalised : null;

    // Only a leading "./" goes (GitQuotedPath.Normalise): a backslash and a trailing space are part of a name that git writes.
    private static string NormalisePath(string path) => GitQuotedPath.Normalise(path);
}
