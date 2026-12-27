using System.Text;

namespace ReviewHost.Core;

/// <summary>
/// Turns the bytes that git writes into text without losing a file name. Git writes a file name byte by byte, and the host runs git with
/// <c>core.quotePath</c> off, so a name that is not valid UTF-8 (the usual way of writing text as bytes) arrives as raw bytes. Read as UTF-8 text,
/// those bytes would become U+FFFD, the replacement character shown for unreadable text, and the name would read as that of a different file whose
/// name really holds that character. Here such a name is written in git's own quoted form instead (<see cref="GitQuotedPath.QuoteBytes"/>), with an
/// octal escape for each byte, which <see cref="GitQuotedPath"/> keeps as written (<see cref="GitQuotedPath.IsLossy"/>). Every name that is valid
/// UTF-8 and every line of file content is decoded as UTF-8, exactly as before.
/// </summary>
public static class GitOutputText
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    // The header lines that hold one name after a keyword, the rest of the line.
    private static readonly string[] NameLines = ["rename from ", "rename to ", "copy from ", "copy to "];

    /// <summary>
    /// The text of a unified diff from its bytes. A header line (from <c>diff --git</c> up to the first <c>@@</c> hunk header) that is not valid UTF-8
    /// has each name in it that is not valid UTF-8 written in git's quoted form: the names of <c>diff --git</c>, <c>---</c>, <c>+++</c>, <c>rename from</c>,
    /// <c>rename to</c>, <c>copy from</c>, <c>copy to</c> and <c>Binary files ... differ</c>. Every other line is decoded as UTF-8, with U+FFFD for bytes
    /// that are not valid UTF-8 as before: hunk lines are file content, and a hunk line never starts with <c>diff --git</c>, so content is never rewritten.
    /// </summary>
    public static string Diff(byte[] output)
    {
        var text = new StringBuilder(output.Length);
        var inHeader = false;
        var start = 0;
        while (true)
        {
            var newline = Array.IndexOf(output, (byte)'\n', start);
            var end = newline < 0 ? output.Length : newline;
            inHeader = AppendLine(text, output.AsSpan(start, end - start), inHeader);
            if (newline < 0)
                return text.ToString();
            text.Append('\n');
            start = newline + 1;
        }
    }

    /// <summary>
    /// The names of a NUL-separated list (<c>git diff --name-only -z</c>), empty entries dropped: a name that is valid UTF-8 as it is, any other in git's
    /// quoted form, so it is the same text as the name in <see cref="Diff"/> without its <c>a/</c> or <c>b/</c> prefix.
    /// </summary>
    public static IReadOnlyList<string> NameList(byte[] output)
    {
        var names = new List<string>();
        var start = 0;
        while (start < output.Length)
        {
            var nul = Array.IndexOf(output, (byte)0, start);
            var end = nul < 0 ? output.Length : nul;
            if (end > start)
                names.Add(Name(output.AsSpan(start, end - start)));
            start = end + 1;
        }
        return names;
    }

    // A name read as UTF-8 when it is valid, otherwise in git's quoted form.
    private static string Name(ReadOnlySpan<byte> name) =>
        System.Text.Unicode.Utf8.IsValid(name) ? GitQuotedPath.KeyOfValidName(Utf8.GetString(name)) : GitQuotedPath.QuoteBytes(name);

    // Appends one line and returns whether the next line is still in the header of a file section.
    private static bool AppendLine(StringBuilder text, ReadOnlySpan<byte> line, bool inHeader)
    {
        if (line.StartsWith("diff --git "u8))
            inHeader = true;
        else if (line.StartsWith("@@"u8))
            inHeader = false;
        if (inHeader && !System.Text.Unicode.Utf8.IsValid(line))
            text.Append(HeaderLine(GitQuotedPath.Latin1.GetString(line)));
        else
            text.Append(Utf8.GetString(line));
        return inHeader;
    }

    // A header line, one character per byte, with each name that is not valid UTF-8 quoted; a line of any other kind is decoded as it is.
    private static string HeaderLine(string line)
    {
        if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            return "diff --git " + Sides(GitQuotedPath.SplitGitHeader(line["diff --git ".Length..]), " ", line["diff --git ".Length..]);
        if (line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal))
            return line[..4] + FileHeader(line[4..]);
        if (NameLines.FirstOrDefault(keyword => line.StartsWith(keyword, StringComparison.Ordinal)) is { } named)
            return named + Token(line[named.Length..]);
        if (line.StartsWith("Binary files ", StringComparison.Ordinal) && line.EndsWith(" differ", StringComparison.Ordinal))
            return "Binary files " + Sides(BinarySides(line["Binary files ".Length..^" differ".Length]), " and ", line["Binary files ".Length..^" differ".Length]) + " differ";
        return Plain(line);
    }

    // The two names joined by the separator, or the text as it is when it could not be split.
    private static string Sides((string Left, string Right)? sides, string separator, string text) =>
        sides is { } s ? Token(s.Left) + separator + Token(s.Right) : Plain(text);

    // The name of a "---" or "+++" header: quoted up to its closing quote, otherwise up to a tab (git ends a name that holds a space with one);
    // what follows the name is kept.
    private static string FileHeader(string rest)
    {
        var end = rest.StartsWith('"') ? GitQuotedPath.QuotedEnd(rest, 0) + 1 : 0;
        if (end <= 0)
            end = rest.IndexOf('\t') is var tab and >= 0 ? tab : rest.Length;
        return Token(rest[..end]) + Plain(rest[end..]);
    }

    /// <summary>
    /// The two names of the text between <c>"Binary files "</c> and <c>" differ"</c>, or null. A quoted left name ends at its closing quote; two names
    /// of the same path (<c>a/P and b/P</c>) split at the middle; a quoted right name that runs to the end starts after the <c>" and "</c> before its
    /// opening quote; otherwise the text splits at <c>/dev/null</c> or at the last <c>" and "</c>.
    /// </summary>
    internal static (string Left, string Right)? BinarySides(string text)
    {
        const string and = " and ";
        if (text.StartsWith('"') && GitQuotedPath.QuotedEnd(text, 0) is var close and > 0 && string.CompareOrdinal(text, close + 1, and, 0, and.Length) == 0)
            return (text[..(close + 1)], text[(close + 1 + and.Length)..]);
        if (SamePathSplit(text, and) is { } same)
            return same;
        var at = text.StartsWith("/dev/null" + and, StringComparison.Ordinal) ? "/dev/null".Length : QuotedRightSplit(text, and);
        return at < 0 ? null : (text[..at], text[(at + and.Length)..]);
    }

    // Where the separator before a quoted right name that ends the text starts, else the last separator, or -1.
    private static int QuotedRightSplit(string text, string and)
    {
        var at = text.EndsWith('"') ? text.IndexOf(and + "\"", StringComparison.Ordinal) : -1;
        while (at >= 0)
        {
            if (GitQuotedPath.QuotedEnd(text, at + and.Length) == text.Length - 1)
                return at;
            at = text.IndexOf(and + "\"", at + 1, StringComparison.Ordinal);
        }
        return text.LastIndexOf(and, StringComparison.Ordinal);
    }

    // "a/P and b/P" split into "a/P" and "b/P" when both sides name the same path, or null.
    private static (string Left, string Right)? SamePathSplit(string text, string and)
    {
        if ((text.Length - and.Length) % 2 != 0)
            return null;
        var half = (text.Length - and.Length) / 2;
        var left = text[..half];
        var right = text[(half + and.Length)..];
        var same = left.StartsWith("a/", StringComparison.Ordinal) && right.StartsWith("b/", StringComparison.Ordinal)
            && string.CompareOrdinal(text, half, and, 0, and.Length) == 0 && left[2..] == right[2..];
        return same ? (left, right) : null;
    }

    // One name as git wrote it, one character per byte: as it is when its bytes are valid UTF-8, otherwise in git's quoted form.
    private static string Token(string token)
    {
        var raw = GitQuotedPath.Latin1.GetBytes(token);
        var quoted = token.Length >= 2 && token[0] == '"' && GitQuotedPath.QuotedEnd(token, 0) == token.Length - 1;
        var name = quoted ? GitQuotedPath.DecodeBytes(token) : raw;
        return System.Text.Unicode.Utf8.IsValid(name) ? Utf8.GetString(raw) : GitQuotedPath.QuoteBytes(name);
    }

    // Text that holds no name, one character per byte, decoded as UTF-8.
    private static string Plain(string text) => Utf8.GetString(GitQuotedPath.Latin1.GetBytes(text));
}
