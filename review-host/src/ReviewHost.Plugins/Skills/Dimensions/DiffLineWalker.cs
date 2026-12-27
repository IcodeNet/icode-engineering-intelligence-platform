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
/// Follows the file and the new-file line number of a unified diff, one line at a time, for the PR risk dimensions that score added code
/// (cognitive complexity, nesting depth, and the conditional and branching counts). A <c>+++</c> header names the file as
/// <see cref="UnifiedDiffLines"/> keys it (<see cref="GitQuotedPath.NewHeaderPath"/>): a name git writes in quotes is decoded, a name that is not
/// valid UTF-8 keeps the quoted text, and <c>/dev/null</c> gives no file. A <c>@@</c> header sets the line number to its new-file start, or 1 when it
/// does not read. Hunk counts are not followed, so a line that starts with <c>+++ </c> is always read as a header.
/// </summary>
internal sealed class DiffLineWalker
{
    private static readonly Regex HunkStart = new(@"@@\s+-?\d+,?\d*\s+\+(\d+),?\d*\s+@@", RegexOptions.CultureInvariant);

    /// <summary>The current file, or empty before the first header and after <c>+++ /dev/null</c>.</summary>
    public string File { get; private set; } = "";

    /// <summary>The new-file number of the current line.</summary>
    public int Line { get; private set; }

    /// <summary>Reads one line and says what it is. The comparisons are the culture-aware ones these readers have always used.</summary>
    public DiffLineKind Read(string line)
    {
        if (line.StartsWith("+++ "))
        {
            File = GitQuotedPath.NewHeaderPath(line[4..]) ?? "";
            return DiffLineKind.FileHeader;
        }
        if (line.StartsWith("@@ "))
        {
            var match = HunkStart.Match(line);
            Line = match.Success && int.TryParse(match.Groups[1].Value, out var n) ? n : 1;
            return DiffLineKind.HunkHeader;
        }
        return line.StartsWith(' ') || line.StartsWith('+') ? DiffLineKind.NewSide : DiffLineKind.Other;
    }

    /// <summary>Moves to the next new-file line, after an added or a context line.</summary>
    public void Advance() => Line++;

    /// <summary>The code of an added line, without its <c>+</c>, or null for a context line and for a line that starts with <c>+++</c>.</summary>
    public static string? AddedCode(string line) =>
        line.StartsWith('+') && !line.StartsWith("+++") ? line[1..] : null;
}
