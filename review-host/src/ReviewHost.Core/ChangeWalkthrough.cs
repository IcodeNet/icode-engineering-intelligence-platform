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


/// <summary>
/// One row of the walkthrough. <see cref="Name"/> is a module (the first two directory levels, as the review effort estimate counts modules),
/// <c>.</c> for files at the repository root, or the source path of a code group; <see cref="IsDocsAndConfig"/> marks the one combined row of the files that the estimate skips.
/// <see cref="Files"/> are the analysed files; <see cref="Deleted"/> are the files the change deletes, which no check reads, so their lines count only in the
/// "What changed" text and the Files and Lines columns agree with the review effort estimate. <see cref="Skipped"/> are the binary files and the files over the
/// size limit that <see cref="DiffService.FilterForReview"/> leaves out before any check reads them; only the combined row has them, and they too are named only
/// in the "What changed" text. <see cref="CodeFile"/> marks a code group: one changed source file (its path is also <see cref="Name"/>) with the tests that
/// carry its name and the documents that name it, whose files are named by their whole path.
/// </summary>
public sealed record WalkthroughArea(
    string Name,
    bool IsDocsAndConfig,
    IReadOnlyList<WalkthroughFile> Files,
    IReadOnlyList<WalkthroughFile> Deleted,
    IReadOnlyList<ReviewSkippedFile>? Skipped = null,
    string? CodeFile = null)
{
    /// <summary>True for a code group (<see cref="CodeFile"/> is set).</summary>
    public bool IsCodeGroup => CodeFile != null;

    /// <summary>The skipped files, or none.</summary>
    public IReadOnlyList<ReviewSkippedFile> SkippedFiles => Skipped ?? Array.Empty<ReviewSkippedFile>();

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
/// Writes the "Walkthrough" section of <c>report.md</c>: a lead sentence, a few plain sentences per area, then one Markdown table with a row per area, all
/// built from the file list and the diff only.
/// The section sits between <see cref="StartMarker"/> and <see cref="EndMarker"/>, so <c>build-pr-comment.sh</c> can show it after the findings table.
/// </summary>
public static class WalkthroughMarkdown
{
    /// <summary>The line before the section.</summary>
    public const string StartMarker = "<!-- eip-walkthrough:start -->";

    /// <summary>The line after the section.</summary>
    public const string EndMarker = "<!-- eip-walkthrough:end -->";

    /// <summary>At most this many module rows; the rest are counted in one line under the table. The combined row is not counted and always shows.</summary>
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

        var modules = rows.Where(a => !a.IsDocsAndConfig).ToList();
        var shown = modules.Take(MaxRows).Concat(rows.Where(a => a.IsDocsAndConfig)).ToList();
        lines.Add(StartMarker);
        lines.Add("### Walkthrough");
        lines.Add("");
        AppendProse(lines, rows, shown);
        lines.Add("| Area | Files | Lines | What changed |");
        lines.Add("| --- | --- | --- | --- |");
        foreach (var area in shown)
        {
            var files = area.Files.Count.ToString(CultureInfo.InvariantCulture);
            lines.Add($"| {AreaCell(area)} | {files} | {LinesText(area.Added, area.Removed)} | {WhatChanged(area)} |");
        }
        if (modules.Count > MaxRows)
        {
            var more = modules.Count - MaxRows;
            lines.Add("");
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"…and {more} more {(more == 1 ? "area" : "areas")}."));
        }
        lines.Add(EndMarker);
        lines.Add("");
    }

    /// <summary>
    /// The prose above the table: one lead sentence that counts the areas, then one bullet per shown row with a few plain sentences from
    /// <see cref="AreaProse"/>, and a blank line. When source files change and no test file does, the lead says so once and the areas do not repeat it.
    /// </summary>
    private static void AppendProse(List<string> lines, IReadOnlyList<WalkthroughArea> rows, IReadOnlyList<WalkthroughArea> shown)
    {
        var files = rows.SelectMany(a => a.Files).ToList();
        var noTests = files.Any(f => f.Kind == WalkthroughFileKind.Source) && files.All(f => f.Kind != WalkthroughFileKind.Test);
        var lead = string.Create(CultureInfo.InvariantCulture, $"The change touches {Counted(rows.Count, "area", "areas")}.");
        lines.Add(noTests ? lead + " No test file changes." : lead);
        lines.Add("");
        foreach (var area in shown)
            lines.Add($"- {AreaCell(area, escapePipe: false)}: {LowerFirst(AreaProse(area, mentionTestGap: !noTests))}");
        var hidden = rows.Count - shown.Count;
        if (hidden > 0)
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"- …and {hidden} more {(hidden == 1 ? "area is" : "areas are")} not listed."));
        lines.Add("");
    }

    /// <summary>
    /// A few plain sentences about one area, from data only: how many files change and by how many lines, what kind of files they are, the files it adds,
    /// deletes and skips, a source change with no test change (when <paramref name="mentionTestGap"/>), and the largest file. Every path is a code span, so a
    /// name from the pull request stays text.
    /// </summary>
    public static string AreaProse(WalkthroughArea area, bool mentionTestGap = true)
    {
        var sentences = new List<string>();
        if (area.Files.Count > 0)
        {
            sentences.Add(ChangeSentence(area));
            sentences.Add(KindSentence(area));
        }
        AppendFileSentences(sentences, area);
        if (mentionTestGap && !area.IsDocsAndConfig && area.Files.Any(f => f.Kind == WalkthroughFileKind.Source) && area.Files.All(f => f.Kind != WalkthroughFileKind.Test))
            sentences.Add("No test file changes in this area.");
        if (LargestFile(area) is { } largest)
            sentences.Add($"The largest change is in {PathSpan(Relative(area, largest.Path), escapePipe: false)} ({LinesText(largest.Added, largest.Removed)}).");
        return sentences.Count == 0 ? "No file changes." : string.Join(" ", sentences);
    }

    // "3 files change, with 12 lines added and 3 removed."
    private static string ChangeSentence(WalkthroughArea area)
    {
        var verb = area.Files.Count == 1 ? "changes" : "change";
        return $"{Counted(area.Files.Count, "file", "files")} {verb}, {LinesPhrase(area.Added, area.Removed)}.";
    }

    // "with 12 lines added and 3 removed", "with 5 lines added and none removed", "with none added and 3 lines removed" or "with no line added or removed".
    private static string LinesPhrase(int added, int removed)
    {
        if (added == 0 && removed == 0)
            return "with no line added or removed";
        if (removed == 0)
            return $"with {Counted(added, "line", "lines")} added and none removed";
        if (added == 0)
            return $"with none added and {Counted(removed, "line", "lines")} removed";
        return string.Create(CultureInfo.InvariantCulture, $"with {Counted(added, "line", "lines")} added and {removed} removed");
    }

    // "It is a test file.", "All are source files." or "They are 2 source files and 1 test file."
    private static string KindSentence(WalkthroughArea area)
    {
        var kinds = Enum.GetValues<WalkthroughFileKind>()
            .Select(kind => (kind, count: area.Files.Count(f => f.Kind == kind)))
            .Where(x => x.count > 0)
            .ToList();
        if (area.Files.Count == 1)
            return $"It is a {KindNoun(kinds[0].kind, 1)}.";
        if (kinds.Count == 1)
            return $"All are {KindNoun(kinds[0].kind, 2)}.";
        var parts = kinds.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.count} {KindNoun(x.kind, x.count)}")).ToList();
        return $"They are {JoinNamed(parts, parts.Count)}.";
    }

    // The files the area adds, deletes and skips, each as one sentence, by path and at most MaxNamedFiles named.
    private static void AppendFileSentences(List<string> sentences, WalkthroughArea area)
    {
        var added = area.Files.Where(f => f.IsNew).Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (added.Count > 0)
            sentences.Add($"It adds {NameList(area, added, escapePipe: false)}.");
        if (area.Deleted.Count > 0)
        {
            var names = NameList(area, area.Deleted.Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal).ToList(), escapePipe: false);
            var removed = area.Deleted.Sum(f => f.Removed);
            sentences.Add(string.Create(CultureInfo.InvariantCulture, $"It deletes {names}, {Counted(removed, "line", "lines")} in all."));
        }
        if (area.SkippedFiles.Count > 0)
            sentences.Add($"No check reads {SkippedList(area, escapePipe: false)}.");
    }

    // The file with the most changed lines, when the area has more than one file and that file has a changed line.
    private static WalkthroughFile? LargestFile(WalkthroughArea area)
    {
        if (area.Files.Count < 2)
            return null;
        var largest = area.Files
            .OrderByDescending(f => f.Added + f.Removed)
            .ThenBy(f => f.Path, StringComparer.Ordinal)
            .First();
        return largest.Added + largest.Removed > 0 ? largest : null;
    }

    // The prose follows a colon, so a sentence that starts with a word ("It deletes", "No file") starts in lower case there.
    private static string LowerFirst(string text) =>
        text.Length > 0 && char.IsUpper(text[0]) ? char.ToLowerInvariant(text[0]) + text[1..] : text;

    private static string Counted(int count, string one, string many) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? one : many)}");

    private static string KindNoun(WalkthroughFileKind kind, int count)
    {
        var noun = kind switch
        {
            WalkthroughFileKind.Source => "source file",
            WalkthroughFileKind.Test => "test file",
            WalkthroughFileKind.Config => "config file",
            WalkthroughFileKind.Docs => "documentation file",
            WalkthroughFileKind.Generated => "generated file",
            _ => "binary file"
        };
        return count == 1 ? noun : noun + "s";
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

        if (LargestFile(area) is { } largest)
            parts.Add($"largest {PathSpan(Relative(area, largest.Path))} ({LinesText(largest.Added, largest.Removed)})");
        return parts.Count == 0 ? "—" : string.Join("; ", parts);
    }

    /// <summary><c>+A / −R</c>, with a true minus sign.</summary>
    public static string LinesText(int added, int removed) =>
        string.Create(CultureInfo.InvariantCulture, $"+{added} / {Minus}{removed}");

    /// <summary>
    /// An untrusted path as a code span inside a table cell, as the comment's <c>code()</c> helper writes it: format characters (such as a right-to-left
    /// override) go, control characters and runs of white space fold to one space, backticks go, the text is cut to <paramref name="max"/> characters with
    /// an ellipsis, and a pipe is escaped so that it cannot end the cell (<paramref name="escapePipe"/>; outside a table the pipe stays as it is, because a
    /// backslash shows literally inside a code span). An empty result is a dash.
    /// </summary>
    public static string PathSpan(string? text, int max = PathMax, bool escapePipe = true)
    {
        var sb = new StringBuilder();
        var space = false;
        foreach (var c in TextNormaliser.StripInvisibleCharacters(text))
        {
            if (c == '`')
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
        return "`" + (escapePipe ? flat.Replace("|", "\\|", StringComparison.Ordinal) : flat) + "`";
    }

    private static string AreaCell(WalkthroughArea area, bool escapePipe = true)
    {
        if (area.IsDocsAndConfig)
            return DocsAndConfigName;
        if (area.CodeFile is { } source)
            return CodeGroupCell(area, PathSpan(source, escapePipe: escapePipe));
        return area.Name == "." ? "Repository root" : PathSpan(area.Name, escapePipe: escapePipe);
    }

    /// <summary>
    /// The name of a code group: the source and what joins it, as in "`src/a/SarifIngest.cs` and its 2 test files", "… and its test file and 1 document"
    /// or "… and 2 documents".
    /// </summary>
    private static string CodeGroupCell(WalkthroughArea area, string source)
    {
        var tests = area.Files.Count(f => f.Kind == WalkthroughFileKind.Test);
        var documents = area.Files.Count(f => f.Kind == WalkthroughFileKind.Docs);
        var parts = new List<string>();
        if (tests > 0)
            parts.Add(tests == 1 ? "its test file" : string.Create(CultureInfo.InvariantCulture, $"its {tests} test files"));
        if (documents > 0)
            parts.Add(Counted(documents, "document", "documents"));
        return parts.Count == 0 ? source : source + " and " + string.Join(" and ", parts);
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

    private static string NameList(WalkthroughArea area, IReadOnlyList<string> paths, bool escapePipe = true) =>
        JoinNamed(paths.Take(MaxNamedFiles).Select(p => PathSpan(Relative(area, p), escapePipe: escapePipe)).ToList(), paths.Count);

    // "a, b and c", or "a, b, c and 2 more" when total is more than the named items.
    private static string JoinNamed(IReadOnlyList<string> named, int total)
    {
        var rest = total - named.Count;
        if (rest > 0)
            return string.Join(", ", named) + string.Create(CultureInfo.InvariantCulture, $" and {rest} more");
        return named.Count == 1 ? named[0] : string.Join(", ", named.Take(named.Count - 1)) + " and " + named[^1];
    }

    // `a.png` (binary), `b.json` (over the size limit) and 1 more: by path, at most MaxNamedFiles named.
    private static string SkippedList(WalkthroughArea area, bool escapePipe = true)
    {
        var sorted = area.SkippedFiles.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        return JoinNamed(sorted.Take(MaxNamedFiles).Select(f => $"{PathSpan(Relative(area, f.Path), escapePipe: escapePipe)} ({SkipWord(f.Reason)})").ToList(), sorted.Count);
    }

    private static string SkipWord(ReviewSkipReason reason) =>
        reason == ReviewSkipReason.Binary ? "binary" : "over the size limit";

    // A file inside a module row is named relative to the module; the root and the combined row name the whole path.
    private static string Relative(WalkthroughArea area, string path)
    {
        if (area.IsDocsAndConfig || area.IsCodeGroup || area.Name == ".")
            return path;
        var prefix = area.Name + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
    }
}
