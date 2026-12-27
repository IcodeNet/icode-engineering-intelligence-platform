using System.Text.RegularExpressions;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>What one line of a unified diff is, for <see cref="DiffLineWalker"/>.</summary>
internal enum DiffLineKind
{
    /// <summary>A <c>+++</c> header: the walker now reads a new file.</summary>
    FileHeader,
    /// <summary>A <c>@@</c> hunk header: the walker's line number is the hunk's first new-file line.</summary>
    HunkHeader,
    /// <summary>An added or a context line, at the walker's line number; the caller calls <see cref="DiffLineWalker.Advance"/> after it.</summary>
    NewSide,
    /// <summary>Any other line, such as a removed line or a <c>diff --git</c> line.</summary>
    Other,
}

/// <summary>
/// Follows the file and the new-file line number of a unified diff, one line at a time, for the readers that need them: the AST metrics hunk
/// ranges and the PR risk dimensions that score added code (cognitive complexity, nesting depth, and the conditional and branching counts). A <c>+++</c> header names the file as
/// <see cref="UnifiedDiffLines"/> keys it (<see cref="GitQuotedPath.NewHeaderPath"/>): a name git writes in quotes is decoded, a name that is not
/// valid UTF-8 keeps the quoted text, and <c>/dev/null</c> gives no file. A <c>@@</c> header sets the line number to its new-file start, or 1 when it
/// does not read, and its old and new line counts (1 when left out) are followed: while either is above zero a line is part of the hunk, so an
/// added line whose text starts with <c>++ </c> (written <c>+++ </c> in the diff) is content, not a header. A <c>diff --git</c>, <c>diff --cc</c> or
/// <c>diff --combined</c> line ends a hunk whose counts are not spent, as in <see cref="UnifiedDiffLines"/>.
/// </summary>
internal sealed class DiffLineWalker
{
    private static readonly Regex HunkStart = new(@"@@\s+-?(\d+),?(\d*)\s+\+(\d+),?(\d*)\s+@@", RegexOptions.CultureInvariant);

    private int _old;
    private int _new;
    // Whether the line just read is a line of a hunk, so an added line that starts with "+++" is content.
    private bool _lineInHunk;

    /// <summary>The current file, or empty before the first header and after <c>+++ /dev/null</c>.</summary>
    public string File { get; private set; } = "";

    /// <summary>The new-file number of the current line.</summary>
    public int Line { get; private set; }

    /// <summary>The new-file line count of the last hunk header that reads, or null when it does not read.</summary>
    public int? HunkNewCount { get; private set; }

    /// <summary>The old-file start line of the last hunk header that reads, or null when it does not read.</summary>
    public int? HunkOldStart { get; private set; }

    private bool InHunk => _old > 0 || _new > 0;

    /// <summary>Reads one line and says what it is. The comparisons are the culture-aware ones these readers have always used.</summary>
    public DiffLineKind Read(string line)
    {
        _lineInHunk = InHunk && !EndsHunk(line);
        if (_lineInHunk)
            return HunkLine(line);
        _old = _new = 0;
        if (line.StartsWith("+++ "))
        {
            File = GitQuotedPath.NewHeaderPath(line[4..]) ?? "";
            return DiffLineKind.FileHeader;
        }
        if (line.StartsWith("@@ "))
        {
            StartHunk(line);
            return DiffLineKind.HunkHeader;
        }
        return Kind(line);
    }

    // A section start (diff --git, diff --cc or diff --combined, as UnifiedDiffLines reads them) or a hunk header ends a hunk whose counts are not spent.
    private static bool EndsHunk(string line) =>
        line.StartsWith("diff --git ") || line.StartsWith("diff --cc ") || line.StartsWith("diff --combined ") || line.StartsWith("@@ ");

    // A line inside a hunk counts against the hunk's old count, its new count or both; a "\ No newline" marker against neither.
    private DiffLineKind HunkLine(string line)
    {
        if (line.StartsWith('-'))
            _old--;
        else if (line.StartsWith('+'))
            _new--;
        else if (!line.StartsWith('\\'))
        {
            _old--;
            _new--;
        }
        return Kind(line);
    }

    private static DiffLineKind Kind(string line) =>
        line.StartsWith(' ') || line.StartsWith('+') ? DiffLineKind.NewSide : DiffLineKind.Other;

    private void StartHunk(string line)
    {
        var match = HunkStart.Match(line);
        if (match.Success && int.TryParse(match.Groups[3].Value, out var start))
        {
            Line = start;
            HunkNewCount = Count(match.Groups[4].Value);
            HunkOldStart = int.TryParse(match.Groups[1].Value, out var oldStart) ? oldStart : null;
            _old = Count(match.Groups[2].Value);
            _new = HunkNewCount.Value;
            return;
        }
        Line = 1;
        HunkNewCount = null;
        HunkOldStart = null;
    }

    private static int Count(string digits) => int.TryParse(digits, out var count) ? count : 1;

    /// <summary>Moves to the next new-file line, after an added or a context line.</summary>
    public void Advance() => Line++;

    /// <summary>
    /// The code of an added line, without its <c>+</c>, or null for a context line. Outside a hunk, a line that starts with <c>+++</c> is not added code.
    /// </summary>
    public string? AddedCode(string line) =>
        line.StartsWith('+') && (_lineInHunk || !line.StartsWith("+++")) ? line[1..] : null;

    /// <summary>
    /// The code of a removed line, without its <c>-</c>, or null for any other line. Outside a hunk, a line that starts with <c>---</c> is a header, not removed code.
    /// </summary>
    public string? RemovedCode(string line) =>
        line.StartsWith('-') && (_lineInHunk || !line.StartsWith("---")) ? line[1..] : null;
}
