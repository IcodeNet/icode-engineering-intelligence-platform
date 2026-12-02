using System.Text;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Groups the changed files of a pull request by area for the "Walkthrough" section of <c>report.md</c>, from the file list and the diff only.
/// The areas are the modules of <see cref="ReviewEffortEstimator.ModuleOf"/> over the files that <see cref="ReviewEffortEstimator.Counts"/> keeps, so the
/// files, lines and modules agree with the review effort estimate. The files that the estimate skips (documentation, config-only, generated and binary)
/// form one combined row. A file that the change deletes is not analysed, so it adds no file or line to a row and is named in its "What changed" text.
/// A file of the diff that is not in the file list, because <see cref="DiffService.FilterForReview"/> left it out as binary or over the size limit, is
/// named in the combined row the same way.
/// </summary>
public static class ChangeWalkthroughBuilder
{
    /// <summary>The walkthrough of the analysed files and the diff of a run, or null when the run has no diff or no changed file.</summary>
    public static ChangeWalkthrough? Build(IReadOnlyList<string> changedFiles, string? unifiedDiff)
    {
        if (unifiedDiff == null)
            return null;

        var lines = ReviewEffortEstimator.CountLines(unifiedDiff);
        var headers = ReadHeaders(unifiedDiff);
        var areas = new AreaGroups();
        var seen = areas.AddAnalysed(changedFiles, lines, headers.Added);
        areas.AddDeleted(headers.Deleted, seen, headers.DeletedLines);
        areas.AddSkipped(headers.Paths, seen, headers.Deleted);
        return areas.ToWalkthrough();
    }

    /// <summary>The kind of a changed file. A counted file is a test, config (a CI definition or dependency manifest) or source; a skipped one is generated, docs, config or binary.</summary>
    internal static WalkthroughFileKind KindOf(string path, bool counted)
    {
        if (counted)
        {
            if (ReviewEffortEstimator.IsTest(path))
                return WalkthroughFileKind.Test;
            return ChangedFileClassifier.Classify(path) == ChangedFileKind.Config ? WalkthroughFileKind.Config : WalkthroughFileKind.Source;
        }
        if (ReviewEffortEstimator.IsGenerated(path))
            return WalkthroughFileKind.Generated;
        return ChangedFileClassifier.Classify(path) switch
        {
            ChangedFileKind.Documentation => WalkthroughFileKind.Docs,
            ChangedFileKind.Config => WalkthroughFileKind.Config,
            ChangedFileKind.Binary => WalkthroughFileKind.Binary,
            _ => WalkthroughFileKind.Source
        };
    }

    /// <summary>
    /// The paths that the diff adds (<c>new file mode</c> or <c>--- /dev/null</c>) and deletes (<c>deleted file mode</c> or <c>+++ /dev/null</c>). Only the header
    /// of each file is read, before its first hunk, so a removed line that starts with <c>--</c> is never taken for a header. A C-quoted path is unquoted.
    /// </summary>
    internal static (HashSet<string> Added, List<string> Deleted) AddedAndDeleted(string? diff)
    {
        var headers = ReadHeaders(diff);
        return (headers.Added, headers.Deleted);
    }

    /// <summary>
    /// The added and deleted paths of <see cref="AddedAndDeleted"/>, the removed lines of each deleted file (its hunks hold only removed lines), and the path
    /// of every file of the diff (its new path), in diff order.
    /// </summary>
    internal static DiffHeaders ReadHeaders(string? diff)
    {
        var reader = new HeaderReader();
        if (!string.IsNullOrEmpty(diff))
        {
            foreach (var raw in diff.Split('\n'))
                reader.Read(raw.TrimEnd('\r'));
        }
        reader.EndFile();
        return reader.Result;
    }

    /// <summary>
    /// A path as git writes it in a header: a path in double quotes is C-quoted, with <c>\"</c>, <c>\\</c>, <c>\t</c>, <c>\n</c> and the other C escapes and
    /// three-digit octal escapes for the bytes of a UTF-8 name. Such a path is unquoted; any other text is returned as it is. Bytes that are not valid UTF-8 become
    /// the replacement character.
    /// </summary>
    internal static string UnquoteGitPath(string text)
    {
        if (text.Length < 2 || text[0] != '"' || text[^1] != '"')
            return text;
        var bytes = new List<byte>(text.Length);
        for (var i = 1; i < text.Length - 1; i++)
        {
            var c = text[i];
            if (c != '\\' || i + 1 >= text.Length - 1)
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
                continue;
            }
            i += ReadEscape(text, i + 1, bytes);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    // Appends the byte of the escape that starts at text[start] (after the backslash) and returns the characters it used.
    private static int ReadEscape(string text, int start, List<byte> bytes)
    {
        if (start + 2 < text.Length - 1 && IsOctal(text[start]) && IsOctal(text[start + 1]) && IsOctal(text[start + 2]))
        {
            bytes.Add((byte)(((text[start] - '0') * 64 + (text[start + 1] - '0') * 8 + (text[start + 2] - '0')) & 0xFF));
            return 3;
        }
        var c = text[start];
        var b = c switch
        {
            'a' => (byte)7,
            'b' => (byte)8,
            't' => (byte)9,
            'n' => (byte)10,
            'v' => (byte)11,
            'f' => (byte)12,
            'r' => (byte)13,
            _ => (byte)0
        };
        if (b != 0)
            bytes.Add(b);
        else
            bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
        return 1;
    }

    private static bool IsOctal(char c) => c is >= '0' and <= '7';

    // `a/<path> b/<path>` with the same path on both sides: the only form whose split is not ambiguous when a path holds a space. Both sides may be C-quoted.
    private static string? SamePathOf(string rest)
    {
        string left;
        string right;
        if (rest.StartsWith('"'))
        {
            var end = QuotedEnd(rest, 0);
            if (end < 0 || end + 2 >= rest.Length || rest[end + 1] != ' ')
                return null;
            left = UnquoteGitPath(rest[..(end + 1)]);
            right = UnquoteGitPath(rest[(end + 2)..]);
        }
        else
        {
            if (rest.Length < 7 || rest.Length % 2 == 0)
                return null;
            var half = (rest.Length - 1) / 2;
            if (rest[half] != ' ')
                return null;
            left = rest[..half];
            right = rest[(half + 1)..];
        }
        if (!left.StartsWith("a/", StringComparison.Ordinal) || !right.StartsWith("b/", StringComparison.Ordinal) || left[2..] != right[2..])
            return null;
        var path = DiffAnalysisHelpers.NormalizePath(left[2..]);
        return path.Length == 0 ? null : path;
    }

    // The index of the closing quote of the quoted text that starts at text[start], or -1.
    private static int QuotedEnd(string text, int start)
    {
        for (var i = start + 1; i < text.Length; i++)
        {
            if (text[i] == '\\')
                i++;
            else if (text[i] == '"')
                return i;
        }
        return -1;
    }

    private static string? HeaderPath(string header, string prefix)
    {
        var text = header;
        var tab = text.IndexOf('\t');
        if (tab >= 0)
            text = text[..tab];
        text = UnquoteGitPath(text.Trim());
        if (text.Length == 0 || text == "/dev/null")
            return null;
        if (text.StartsWith(prefix, StringComparison.Ordinal))
            text = text[prefix.Length..];
        return DiffAnalysisHelpers.NormalizePath(text);
    }

    /// <summary>The paths read from the file headers of a diff.</summary>
    internal sealed record DiffHeaders(HashSet<string> Added, List<string> Deleted, Dictionary<string, int> DeletedLines, List<string> Paths);

    // Reads the header lines of each file of a diff, one line at a time.
    private sealed class HeaderReader
    {
        public DiffHeaders Result { get; } = new(new HashSet<string>(StringComparer.Ordinal), new List<string>(), new Dictionary<string, int>(StringComparer.Ordinal), new List<string>());

        private bool _inHeader = true;
        private string? _oldPath;
        private bool _oldIsNull;
        private string? _gitPath;
        private string? _newPath;
        private string? _deletedPath;

        public void Read(string line)
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                EndFile();
                _inHeader = true;
                _gitPath = SamePathOf(line["diff --git ".Length..]);
                return;
            }
            if (!_inHeader)
            {
                if (_deletedPath != null && line.StartsWith('-'))
                    Result.DeletedLines[_deletedPath] = Result.DeletedLines.GetValueOrDefault(_deletedPath) + 1;
                return;
            }
            if (line.StartsWith("@@", StringComparison.Ordinal))
                _inHeader = false;
            else
                ReadHeaderLine(line);
        }

        // The path of the file that ends, its new path when the headers give one, joins the paths of the diff.
        public void EndFile()
        {
            var path = _newPath ?? _gitPath;
            if (path != null && !Result.Paths.Contains(path, StringComparer.Ordinal))
                Result.Paths.Add(path);
            _oldPath = null;
            _oldIsNull = false;
            _gitPath = null;
            _newPath = null;
            _deletedPath = null;
        }

        private void ReadHeaderLine(string line)
        {
            // An empty file has no --- and +++ lines: its mode line and the path of the diff --git line tell.
            if (_gitPath != null && line.StartsWith("new file mode", StringComparison.Ordinal))
                Result.Added.Add(_gitPath);
            else if (_gitPath != null && line.StartsWith("deleted file mode", StringComparison.Ordinal))
                AddDeleted(_gitPath);
            else if (line.StartsWith("rename to ", StringComparison.Ordinal))
                _newPath = HeaderPath(line["rename to ".Length..], "");
            else if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                _oldPath = HeaderPath(line[4..], "a/");
                _oldIsNull = _oldPath == null;
            }
            else if (line.StartsWith("+++ ", StringComparison.Ordinal))
                ReadNewPath(HeaderPath(line[4..], "b/"));
        }

        private void ReadNewPath(string? path)
        {
            if (path == null)
            {
                if (_oldPath != null)
                    AddDeleted(_oldPath);
                return;
            }
            _newPath = path;
            if (_oldIsNull)
                Result.Added.Add(path);
        }

        private void AddDeleted(string path)
        {
            _deletedPath = path;
            if (!Result.Deleted.Contains(path, StringComparer.Ordinal))
                Result.Deleted.Add(path);
        }
    }

    // The files of each module and of the combined row, in the order they are added.
    private sealed class AreaGroups
    {
        private readonly Dictionary<string, (List<WalkthroughFile> Files, List<WalkthroughFile> Deleted)> _modules = new(StringComparer.Ordinal);
        private readonly List<WalkthroughFile> _docsFiles = new();
        private readonly List<WalkthroughFile> _docsDeleted = new();
        private readonly List<WalkthroughSkippedFile> _docsSkipped = new();

        // The analysed files, each once; returns every path seen, also in its unquoted form when the file list has it C-quoted.
        public HashSet<string> AddAnalysed(IReadOnlyList<string> changedFiles, Dictionary<string, (int Added, int Removed)> lines, HashSet<string> added)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in changedFiles)
            {
                var path = DiffAnalysisHelpers.NormalizePath(file);
                if (path.Length == 0 || !seen.Add(path))
                    continue;
                seen.Add(DiffAnalysisHelpers.NormalizePath(UnquoteGitPath(path)));
                var count = lines.GetValueOrDefault(path);
                var counted = ReviewEffortEstimator.Counts(path);
                var entry = new WalkthroughFile(path, KindOf(path, counted), count.Added, count.Removed, added.Contains(path));
                if (counted)
                    ModuleEntry(path).Files.Add(entry);
                else
                    _docsFiles.Add(entry);
            }
            return seen;
        }

        public void AddDeleted(List<string> deleted, HashSet<string> seen, Dictionary<string, int> removedLines)
        {
            foreach (var path in deleted.Where(p => !seen.Contains(p)))
            {
                var counted = ReviewEffortEstimator.Counts(path);
                var gone = new WalkthroughFile(path, KindOf(path, counted), 0, removedLines.GetValueOrDefault(path), false);
                if (counted)
                    ModuleEntry(path).Deleted.Add(gone);
                else
                    _docsDeleted.Add(gone);
            }
        }

        // A file of the diff that is neither in the file list nor deleted was left out by DiffService.FilterForReview: binary by its extension, otherwise too large.
        public void AddSkipped(List<string> paths, HashSet<string> seen, List<string> deleted)
        {
            foreach (var path in paths.Where(p => !seen.Contains(p) && !deleted.Contains(p, StringComparer.Ordinal)))
                _docsSkipped.Add(new WalkthroughSkippedFile(path, DiffService.IsBinaryPath(path) ? WalkthroughSkipReason.Binary : WalkthroughSkipReason.OverSizeLimit));
        }

        public ChangeWalkthrough? ToWalkthrough()
        {
            var areas = _modules
                .Select(kv => new WalkthroughArea(kv.Key, false, kv.Value.Files, kv.Value.Deleted))
                .ToList();
            if (_docsFiles.Count > 0 || _docsDeleted.Count > 0 || _docsSkipped.Count > 0)
                areas.Add(new WalkthroughArea(WalkthroughMarkdown.DocsAndConfigName, true, _docsFiles, _docsDeleted, _docsSkipped));
            return areas.Count == 0 ? null : new ChangeWalkthrough(areas);
        }

        private (List<WalkthroughFile> Files, List<WalkthroughFile> Deleted) ModuleEntry(string path)
        {
            var name = ReviewEffortEstimator.ModuleOf(path);
            if (!_modules.TryGetValue(name, out var entry))
            {
                entry = (new List<WalkthroughFile>(), new List<WalkthroughFile>());
                _modules[name] = entry;
            }
            return entry;
        }
    }
}
