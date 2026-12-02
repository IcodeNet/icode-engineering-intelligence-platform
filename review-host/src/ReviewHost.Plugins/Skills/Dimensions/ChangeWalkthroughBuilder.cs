using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Groups the changed files of a pull request by area for the "Walkthrough" section of <c>report.md</c>, from the file list and the diff only.
/// The areas are the modules of <see cref="ReviewEffortEstimator.ModuleOf"/> over the files that <see cref="ReviewEffortEstimator.Counts"/> keeps, so the
/// files, lines and modules agree with the review effort estimate. The files that the estimate skips (documentation, config-only, generated and binary)
/// form one combined row. A file that the change deletes is not analysed, so it adds no file or line to a row and is named in its "What changed" text.
/// </summary>
public static class ChangeWalkthroughBuilder
{
    /// <summary>The walkthrough of the analysed files and the diff of a run, or null when the run has no diff or no changed file.</summary>
    public static ChangeWalkthrough? Build(IReadOnlyList<string> changedFiles, string? unifiedDiff)
    {
        if (unifiedDiff == null)
            return null;

        var lines = ReviewEffortEstimator.CountLines(unifiedDiff);
        var (added, deleted) = AddedAndDeleted(unifiedDiff);

        var modules = new Dictionary<string, (List<WalkthroughFile> Files, List<WalkthroughFile> Deleted)>(StringComparer.Ordinal);
        var skippedFiles = new List<WalkthroughFile>();
        var skippedDeleted = new List<WalkthroughFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        (List<WalkthroughFile> Files, List<WalkthroughFile> Deleted) ModuleEntry(string path)
        {
            var name = ReviewEffortEstimator.ModuleOf(path);
            if (!modules.TryGetValue(name, out var entry))
            {
                entry = (new List<WalkthroughFile>(), new List<WalkthroughFile>());
                modules[name] = entry;
            }
            return entry;
        }

        foreach (var file in changedFiles)
        {
            var path = DiffAnalysisHelpers.NormalizePath(file);
            if (path.Length == 0 || !seen.Add(path))
                continue;
            var count = lines.GetValueOrDefault(path);
            var counted = ReviewEffortEstimator.Counts(path);
            var entry = new WalkthroughFile(path, KindOf(path, counted), count.Added, count.Removed, added.Contains(path));
            if (counted)
                ModuleEntry(path).Files.Add(entry);
            else
                skippedFiles.Add(entry);
        }

        foreach (var path in deleted)
        {
            if (seen.Contains(path))
                continue;
            var counted = ReviewEffortEstimator.Counts(path);
            var gone = new WalkthroughFile(path, KindOf(path, counted), 0, lines.GetValueOrDefault(path).Removed, false);
            if (counted)
                ModuleEntry(path).Deleted.Add(gone);
            else
                skippedDeleted.Add(gone);
        }

        var areas = modules
            .Select(kv => new WalkthroughArea(kv.Key, false, kv.Value.Files, kv.Value.Deleted))
            .ToList();
        if (skippedFiles.Count > 0 || skippedDeleted.Count > 0)
            areas.Add(new WalkthroughArea(WalkthroughMarkdown.DocsAndConfigName, true, skippedFiles, skippedDeleted));
        return areas.Count == 0 ? null : new ChangeWalkthrough(areas);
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
    /// of each file is read, before its first hunk, so a removed line that starts with <c>--</c> is never taken for a header.
    /// </summary>
    internal static (HashSet<string> Added, List<string> Deleted) AddedAndDeleted(string? diff)
    {
        var added = new HashSet<string>(StringComparer.Ordinal);
        var deleted = new List<string>();
        if (string.IsNullOrEmpty(diff))
            return (added, deleted);

        var inHeader = true;
        string? oldPath = null;
        var oldIsNull = false;
        string? gitPath = null;
        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                inHeader = true;
                oldPath = null;
                oldIsNull = false;
                gitPath = SamePathOf(line["diff --git ".Length..]);
                continue;
            }
            if (!inHeader)
                continue;
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                inHeader = false;
                continue;
            }
            // An empty file has no --- and +++ lines: its mode line and the path of the diff --git line tell.
            if (gitPath != null && line.StartsWith("new file mode", StringComparison.Ordinal))
                added.Add(gitPath);
            else if (gitPath != null && line.StartsWith("deleted file mode", StringComparison.Ordinal) && !deleted.Contains(gitPath, StringComparer.Ordinal))
                deleted.Add(gitPath);
            else if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                var path = HeaderPath(line[4..], "a/");
                oldIsNull = path == null;
                oldPath = path;
            }
            else if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var path = HeaderPath(line[4..], "b/");
                if (path == null && oldPath != null && !deleted.Contains(oldPath, StringComparer.Ordinal))
                    deleted.Add(oldPath);
                else if (path != null && oldIsNull)
                    added.Add(path);
            }
        }
        return (added, deleted);
    }

    // `a/<path> b/<path>` with the same path on both sides: the only form whose split is not ambiguous when a path holds a space.
    private static string? SamePathOf(string rest)
    {
        if (rest.Length < 7 || rest.Length % 2 == 0)
            return null;
        var half = (rest.Length - 1) / 2;
        var left = rest[..half];
        var right = rest[(half + 1)..];
        if (rest[half] != ' ' || !left.StartsWith("a/", StringComparison.Ordinal) || !right.StartsWith("b/", StringComparison.Ordinal) || left[2..] != right[2..])
            return null;
        var path = DiffAnalysisHelpers.NormalizePath(left[2..]);
        return path.Length == 0 ? null : path;
    }

    private static string? HeaderPath(string header, string prefix)
    {
        var text = header;
        var tab = text.IndexOf('\t');
        if (tab >= 0)
            text = text[..tab];
        text = text.Trim();
        if (text.Length == 0 || text == "/dev/null")
            return null;
        if (text.StartsWith(prefix, StringComparison.Ordinal))
            text = text[prefix.Length..];
        return DiffAnalysisHelpers.NormalizePath(text);
    }
}
