using System.Globalization;
using System.Text;

namespace ReviewHost.Core;

/// <summary>What a changed file is in the walkthrough. The order is the order of the counts in the "What changed" column.</summary>
public enum WalkthroughFileKind
{
    /// <summary>Source code, and any file that counts towards the review effort and is neither a test nor config.</summary>
    Source,

    /// <summary>A test file, by the rule of the review effort estimate.</summary>
    Test,

    /// <summary>A data or settings file. A CI definition or dependency manifest counts towards the effort and is shown as config.</summary>
    Config,

    /// <summary>Documentation.</summary>
    Docs,

    /// <summary>Generated output by its name.</summary>
    Generated,

    /// <summary>A binary file by its extension.</summary>
    Binary
}

/// <summary>One changed file of the walkthrough: its repository-relative path, kind, added and removed lines, and whether the change adds it.</summary>
public sealed record WalkthroughFile(string Path, WalkthroughFileKind Kind, int Added, int Removed, bool IsNew);

/// <summary>Why no check reads a changed file that is in the diff.</summary>
public enum WalkthroughSkipReason
{
    /// <summary>A binary file by its extension.</summary>
    Binary,

    /// <summary>A file larger than <c>EIP_MAX_FILE_BYTES</c>.</summary>
    OverSizeLimit
}

/// <summary>A changed file of the diff that the host leaves out before any check reads it: its repository-relative path and why.</summary>
public sealed record WalkthroughSkippedFile(string Path, WalkthroughSkipReason Reason);

/// <summary>
/// One row of the walkthrough. <see cref="Name"/> is a module (the first two directory levels, as the review effort estimate counts modules), or
/// <c>.</c> for files at the repository root; <see cref="IsDocsAndConfig"/> marks the one combined row of the files that the estimate skips.
/// <see cref="Files"/> are the analysed files; <see cref="Deleted"/> are the files the change deletes, which no check reads, so their lines count only in the
/// "What changed" text and the Files and Lines columns agree with the review effort estimate. <see cref="Skipped"/> are the binary files and the files over the
/// size limit that the host leaves out before any check reads them; only the combined row has them, and they too are named only in the "What changed" text.
/// </summary>
public sealed record WalkthroughArea(
    string Name,
    bool IsDocsAndConfig,
    IReadOnlyList<WalkthroughFile> Files,
    IReadOnlyList<WalkthroughFile> Deleted,
    IReadOnlyList<WalkthroughSkippedFile>? Skipped = null)
{
    /// <summary>The skipped files, or none.</summary>
    public IReadOnlyList<WalkthroughSkippedFile> SkippedFiles => Skipped ?? Array.Empty<WalkthroughSkippedFile>();

    /// <summary>The lines that order the row: the changed lines of the analysed files, or the removed lines of the deleted files when the row has only deletions.</summary>
    public int SortLines => Files.Count == 0 ? Deleted.Sum(f => f.Removed) : Added + Removed;

    /// <summary>Added lines of the analysed files.</summary>
    public int Added => Files.Sum(f => f.Added);

    /// <summary>Removed lines of the analysed files.</summary>
    public int Removed => Files.Sum(f => f.Removed);
}

/// <summary>The changed files of a pull request grouped by area, for the "Walkthrough" section of <c>report.md</c>.</summary>
public sealed record ChangeWalkthrough(IReadOnlyList<WalkthroughArea> Areas);

/// <summary>
/// Writes the "Walkthrough" section of <c>report.md</c>: one Markdown table with a row per area, built from the file list and the diff only.
/// The section sits between <see cref="StartMarker"/> and <see cref="EndMarker"/>, so <c>build-pr-comment.sh</c> can show it after the findings table.
/// </summary>
public static class WalkthroughMarkdown
{
    /// <summary>The line before the section.</summary>
    public const string StartMarker = "<!-- eip-walkthrough:start -->";

    /// <summary>The line after the section.</summary>
    public const string EndMarker = "<!-- eip-walkthrough:end -->";

    /// <summary>At most this many rows; the rest are counted in one line under the table.</summary>
    public const int MaxRows = 10;

    /// <summary>A path in the table is cut to this many characters.</summary>
    public const int PathMax = 200;

    /// <summary>At most this many added or deleted files are named in a row; the rest are counted.</summary>
    public const int MaxNamedFiles = 3;

    /// <summary>The name of the combined row of documentation, config-only, generated and binary files and the files over the size limit.</summary>
    public const string DocsAndConfigName = "Docs and config";

    private const char Minus = '−';

    /// <summary>
    /// The rows in table order: most changed lines first (for a row that only deletes files, the lines it deletes), then most files, then the area name.
    /// The combined row always comes last.
    /// </summary>
    public static IReadOnlyList<WalkthroughArea> Order(ChangeWalkthrough walkthrough) =>
        walkthrough.Areas
            .Where(a => a.Files.Count > 0 || a.Deleted.Count > 0 || a.SkippedFiles.Count > 0)
            .OrderBy(a => a.IsDocsAndConfig ? 1 : 0)
            .ThenByDescending(a => a.SortLines)
            .ThenByDescending(a => a.Files.Count)
            .ThenBy(a => a.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>Appends the section, with a blank line after it, when <paramref name="walkthrough"/> has a row. Appends nothing otherwise.</summary>
    public static void AppendSection(List<string> lines, ChangeWalkthrough? walkthrough)
    {
        if (walkthrough == null)
            return;
        var rows = Order(walkthrough);
        if (rows.Count == 0)
            return;

        lines.Add(StartMarker);
        lines.Add("### Walkthrough");
        lines.Add("");
        lines.Add("| Area | Files | Lines | What changed |");
        lines.Add("| --- | --- | --- | --- |");
        foreach (var area in rows.Take(MaxRows))
        {
            var files = area.Files.Count.ToString(CultureInfo.InvariantCulture);
            lines.Add($"| {AreaCell(area)} | {files} | {LinesText(area.Added, area.Removed)} | {WhatChanged(area)} |");
        }
        if (rows.Count > MaxRows)
        {
            var more = rows.Count - MaxRows;
            lines.Add("");
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"…and {more} more {(more == 1 ? "area" : "areas")}."));
        }
        lines.Add(EndMarker);
        lines.Add("");
    }

    /// <summary>The "What changed" text of a row: the counts by kind, the added, deleted and skipped files and the largest file, from data only.</summary>
    public static string WhatChanged(WalkthroughArea area)
    {
        var parts = new List<string>();
        var counts = Enum.GetValues<WalkthroughFileKind>()
            .Select(kind => (kind, count: area.Files.Count(f => f.Kind == kind)))
            .Where(x => x.count > 0)
            .Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.count} {KindWord(x.kind, x.count)}"))
            .ToList();
        if (counts.Count > 0)
            parts.Add(string.Join(", ", counts));

        var added = area.Files.Where(f => f.IsNew).Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (added.Count > 0)
            parts.Add("adds " + NameList(area, added));
        if (area.Deleted.Count > 0)
        {
            var removed = area.Deleted.Sum(f => f.Removed);
            var names = NameList(area, area.Deleted.Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal).ToList());
            parts.Add("deletes " + names + string.Create(CultureInfo.InvariantCulture, $" ({Minus}{removed})"));
        }
        if (area.SkippedFiles.Count > 0)
            parts.Add("skips " + SkippedList(area));

        if (area.Files.Count > 1)
        {
            var largest = area.Files
                .OrderByDescending(f => f.Added + f.Removed)
                .ThenBy(f => f.Path, StringComparer.Ordinal)
                .First();
            if (largest.Added + largest.Removed > 0)
                parts.Add($"largest {PathSpan(Relative(area, largest.Path))} ({LinesText(largest.Added, largest.Removed)})");
        }
        return parts.Count == 0 ? "—" : string.Join("; ", parts);
    }

    /// <summary><c>+A / −R</c>, with a true minus sign.</summary>
    public static string LinesText(int added, int removed) =>
        string.Create(CultureInfo.InvariantCulture, $"+{added} / {Minus}{removed}");

    /// <summary>
    /// An untrusted path as a code span inside a table cell, as the comment's <c>code()</c> helper writes it: format characters (such as a right-to-left
    /// override) go, control characters and runs of white space fold to one space, backticks go, the text is cut to <paramref name="max"/> characters with
    /// an ellipsis, and a pipe is escaped so that it cannot end the cell. An empty result is a dash.
    /// </summary>
    public static string PathSpan(string? text, int max = PathMax)
    {
        var sb = new StringBuilder();
        var space = false;
        foreach (var c in text ?? "")
        {
            var category = char.GetUnicodeCategory(c);
            if (category == UnicodeCategory.Format || c == '`')
                continue;
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
                sb.Append(' ');
            space = false;
            sb.Append(c);
        }
        var flat = sb.ToString();
        if (flat.Length > max)
        {
            var cut = max - 1;
            // Never split a surrogate pair.
            if (cut > 0 && char.IsHighSurrogate(flat[cut - 1]))
                cut--;
            flat = flat[..cut].TrimEnd() + "…";
        }
        if (flat.Length == 0)
            return "—";
        return "`" + flat.Replace("|", "\\|", StringComparison.Ordinal) + "`";
    }

    private static string AreaCell(WalkthroughArea area)
    {
        if (area.IsDocsAndConfig)
            return DocsAndConfigName;
        return area.Name == "." ? "Repository root" : PathSpan(area.Name);
    }

    private static string KindWord(WalkthroughFileKind kind, int count) => kind switch
    {
        WalkthroughFileKind.Source => "source",
        WalkthroughFileKind.Test => count == 1 ? "test" : "tests",
        WalkthroughFileKind.Config => "config",
        WalkthroughFileKind.Docs => count == 1 ? "doc" : "docs",
        WalkthroughFileKind.Generated => "generated",
        _ => "binary"
    };

    private static string NameList(WalkthroughArea area, IReadOnlyList<string> paths) =>
        JoinNamed(paths.Take(MaxNamedFiles).Select(p => PathSpan(Relative(area, p))).ToList(), paths.Count);

    // "a, b and c", or "a, b, c and 2 more" when total is more than the named items.
    private static string JoinNamed(IReadOnlyList<string> named, int total)
    {
        var rest = total - named.Count;
        if (rest > 0)
            return string.Join(", ", named) + string.Create(CultureInfo.InvariantCulture, $" and {rest} more");
        return named.Count == 1 ? named[0] : string.Join(", ", named.Take(named.Count - 1)) + " and " + named[^1];
    }

    // `a.png` (binary), `b.json` (over the size limit) and 1 more: by path, at most MaxNamedFiles named.
    private static string SkippedList(WalkthroughArea area)
    {
        var sorted = area.SkippedFiles.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        return JoinNamed(sorted.Take(MaxNamedFiles).Select(f => $"{PathSpan(Relative(area, f.Path))} ({SkipWord(f.Reason)})").ToList(), sorted.Count);
    }

    private static string SkipWord(WalkthroughSkipReason reason) =>
        reason == WalkthroughSkipReason.Binary ? "binary" : "over the size limit";

    // A file inside a module row is named relative to the module; the root and the combined row name the whole path.
    private static string Relative(WalkthroughArea area, string path)
    {
        if (area.IsDocsAndConfig || area.Name == ".")
            return path;
        var prefix = area.Name + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
    }
}
