using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Groups the changed files of a pull request by area for the "Walkthrough" section of <c>report.md</c>, from the file list and the diff only.
/// The areas are the modules of <see cref="ReviewEffortEstimator.ModuleOf"/> over the files that <see cref="ReviewEffortEstimator.Counts"/> keeps, so the
/// files, the modules and the added and removed lines agree with the review effort estimate (its <c>Files</c>, <c>Modules</c>, <c>LinesAdded</c> and
/// <c>LinesRemoved</c>; the rows show no weighted lines, so they do not match its <c>WeightedLines</c>). The files that the estimate skips (documentation, config-only, generated and binary)
/// form one combined row. A file that the change deletes is not analysed, so it adds no file or line to a row and is named in its "What changed" text.
/// The files that <see cref="DiffService.Filter"/> leaves out as binary or over the size limit are named in the combined row the same way, with their reason;
/// a path it leaves out as missing (a deleted file, a submodule, a symbolic link to a directory) or unreadable is not named.
/// Last, <see cref="WalkthroughCodeGroups"/> moves a source file with the tests that carry its name and the documents that name it to a row of its own.
/// </summary>
public static class ChangeWalkthroughBuilder
{
    /// <summary>
    /// The walkthrough of the analysed files and the diff of a run, or null when the run has no diff or no changed file. <paramref name="skipped"/> are the
    /// paths that <see cref="DiffService.Filter"/> leaves out of <paramref name="changedFiles"/>, with their reasons.
    /// </summary>
    public static ChangeWalkthrough? Build(IReadOnlyList<string> changedFiles, string? unifiedDiff, IReadOnlyList<ReviewSkippedFile>? skipped = null)
    {
        if (unifiedDiff == null)
            return null;

        var lines = ReviewEffortEstimator.CountLines(unifiedDiff);
        var headers = ReadHeaders(unifiedDiff);
        var areas = new AreaGroups();
        var seen = areas.AddAnalysed(changedFiles, lines, headers.Added);
        areas.AddDeleted(headers.Deleted, seen, headers.DeletedLines);
        areas.AddSkipped(skipped ?? Array.Empty<ReviewSkippedFile>(), seen, headers.Deleted);
        return WalkthroughCodeGroups.Apply(areas.ToWalkthrough(), unifiedDiff);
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

    /// <summary>The added and deleted paths of <see cref="AddedAndDeleted"/>, and the removed lines of each deleted file (its hunks hold only removed lines).</summary>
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

    // `a/<path> b/<path>` with the same path on both sides: the only form whose split is not ambiguous when a path holds a space. Both sides may be C-quoted.
    private static string? SamePathOf(string rest)
    {
        string left;
        string right;
        if (rest.StartsWith('"'))
        {
            var end = GitQuotedPath.QuotedEnd(rest, 0);
            if (end < 0 || end + 2 >= rest.Length || rest[end + 1] != ' ')
                return null;
            left = GitQuotedPath.Unquote(rest[..(end + 1)]);
            right = GitQuotedPath.Unquote(rest[(end + 2)..]);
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
        var path = GitQuotedPath.Normalise(left[2..]);
        return path.Length == 0 ? null : path;
    }

    private static string? HeaderPath(string header, string prefix) =>
        GitQuotedPath.HeaderPath(header, prefix) is { } path ? GitQuotedPath.Normalise(path) : null;

    /// <summary>
    /// The paths read from the file headers of a diff. <c>Renamed</c> holds each rename (<c>rename from</c> and <c>rename to</c> lines) as its old and new
    /// path; a renamed file is in neither <c>Added</c> nor <c>Deleted</c>.
    /// </summary>
    internal sealed record DiffHeaders(HashSet<string> Added, List<string> Deleted, Dictionary<string, int> DeletedLines, List<(string From, string To)> Renamed);

    // Reads the header lines of each file of a diff, one line at a time.
    private sealed class HeaderReader
    {
        public DiffHeaders Result { get; } = new(new HashSet<string>(StringComparer.Ordinal), new List<string>(), new Dictionary<string, int>(StringComparer.Ordinal), new List<(string From, string To)>());

        private bool _inHeader = true;
        private string? _oldPath;
        private bool _oldIsNull;
        private string? _gitPath;
        private string? _deletedPath;
        private string? _renamedFrom;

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

        // Clears the state of the file that ends.
        public void EndFile()
        {
            _oldPath = null;
            _oldIsNull = false;
            _gitPath = null;
            _deletedPath = null;
            _renamedFrom = null;
        }

        // Each header line is read by the first reader that takes it.
        private void ReadHeaderLine(string line)
        {
            _ = ReadModeLine(line) || ReadRenameLine(line) || ReadPathLine(line);
        }

        // An empty file has no --- and +++ lines: its mode line and the path of the diff --git line tell.
        private bool ReadModeLine(string line)
        {
            if (_gitPath == null)
                return false;
            if (line.StartsWith("new file mode", StringComparison.Ordinal))
            {
                Result.Added.Add(_gitPath);
                return true;
            }
            if (!line.StartsWith("deleted file mode", StringComparison.Ordinal))
                return false;
            AddDeleted(_gitPath);
            return true;
        }

        private bool ReadRenameLine(string line)
        {
            if (line.StartsWith("rename from ", StringComparison.Ordinal))
            {
                _renamedFrom = RenamePath(line["rename from ".Length..]);
                return true;
            }
            if (!line.StartsWith("rename to ", StringComparison.Ordinal))
                return false;
            AddRename(RenamePath(line["rename to ".Length..]));
            return true;
        }

        private void AddRename(string? to)
        {
            if (_renamedFrom != null && to != null)
                Result.Renamed.Add((_renamedFrom, to));
            _renamedFrom = null;
        }

        private bool ReadPathLine(string line)
        {
            if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                _oldPath = HeaderPath(line[4..], "a/");
                _oldIsNull = _oldPath == null;
                return true;
            }
            if (!line.StartsWith("+++ ", StringComparison.Ordinal))
                return false;
            ReadNewPath(HeaderPath(line[4..], "b/"));
            return true;
        }

        // The path of a rename line has no a/ or b/ prefix, and may be C-quoted.
        private static string? RenamePath(string text)
        {
            var path = GitQuotedPath.LinePath(text) is { } decoded ? GitQuotedPath.Normalise(decoded) : "";
            return path.Length == 0 ? null : path;
        }

        private void ReadNewPath(string? path)
        {
            if (path == null)
            {
                if (_oldPath != null)
                    AddDeleted(_oldPath);
                return;
            }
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
        private readonly List<ReviewSkippedFile> _docsSkipped = new();

        // The analysed files, each once; returns every path seen. The file list is literal (git diff --name-only -z), so it is never unquoted:
        // a file named "a.ts" with its quotes and a file named a.ts are two files.
        public HashSet<string> AddAnalysed(IReadOnlyList<string> changedFiles, Dictionary<string, (int Added, int Removed)> lines, HashSet<string> added)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in changedFiles)
            {
                var path = GitQuotedPath.Normalise(file);
                if (path.Length == 0 || !seen.Add(path))
                    continue;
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

        // The binary files and the files over the size limit that DiffService.Filter reports, each once; a deleted or analysed path is shown elsewhere.
        public void AddSkipped(IReadOnlyList<ReviewSkippedFile> skipped, HashSet<string> seen, List<string> deleted)
        {
            var named = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in skipped.Where(f => f.Reason is ReviewSkipReason.Binary or ReviewSkipReason.OverSizeLimit))
            {
                var path = GitQuotedPath.Normalise(file.Path);
                if (path.Length > 0 && !seen.Contains(path) && !deleted.Contains(path, StringComparer.Ordinal) && named.Add(path))
                    _docsSkipped.Add(file with { Path = path });
            }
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
