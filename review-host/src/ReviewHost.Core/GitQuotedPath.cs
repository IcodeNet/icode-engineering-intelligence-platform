using System.Text;

namespace ReviewHost.Core;

/// <summary>Paths that git writes in C-quoted form in diff headers and file lists, and the paths of the header lines of a diff.</summary>
/// <remarks>
/// Git writes a path in double quotes when it holds a control character, a double quote, a backslash or (with <c>core.quotePath</c> on, the default)
/// a byte above 0x7F. Inside the quotes, <c>\"</c> and <c>\\</c> stand for themselves, <c>\a \b \t \n \v \f \r</c> for the C control characters and
/// <c>\NNN</c> (three octal digits, <c>\000</c> to <c>\377</c>) for one byte; the bytes of a name are UTF-8. A space, even at the end of a name, is not quoted.
/// </remarks>
public static class GitQuotedPath
{
    // Strict UTF-8 with the replacement character: an invalid byte sequence becomes U+FFFD and decoding never throws.
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    // One character per byte (ISO-8859-1), so raw bytes of git output can be split with string methods and turned back into the same bytes.
    internal static readonly Encoding Latin1 = Encoding.Latin1;

    /// <summary>
    /// A path as git writes it in a header: a path in double quotes is C-quoted and is decoded; any other text is returned as it is.
    /// Fallbacks, which never throw: an escape that git does not write (a backslash before any other character, before fewer than three octal digits,
    /// or before an octal value above <c>\377</c>) is kept as written, backslash included; and a lone backslash before the closing quote is kept.
    /// A name whose bytes are not valid UTF-8 (the usual way of writing text as bytes) has no exact form as text: decoding it would put the
    /// replacement character U+FFFD (the symbol, often a question mark in a diamond, shown for unreadable text) in place of the bad bytes, and so give the name of a
    /// different file whose name really holds that character. Such a name is returned as written instead, quotes and escapes included, and
    /// <see cref="IsLossy"/> is true for it.
    /// </summary>
    public static string Unquote(string text)
    {
        if (!IsQuoted(text))
            return text;
        var bytes = Decode(text);
        return IsUtf8(bytes) ? Utf8.GetString(bytes) : text;
    }

    /// <summary>
    /// True when <paramref name="path"/> is a quoted name that <see cref="Unquote"/> kept as written because its bytes are not valid UTF-8: the
    /// name of a file whose real name cannot be written as text without losing bytes. A caller must not open a file by such a name: the name on
    /// disk is the bytes, not this text. Its added lines in the diff are still read.
    /// </summary>
    public static bool IsLossy(string path) => IsQuoted(path) && !IsUtf8(Decode(path));

    /// <summary>
    /// The form of <paramref name="path"/> that globs are matched against: for a name kept as written (<see cref="IsLossy"/>), the name decoded with the
    /// replacement character U+FFFD in place of each byte sequence that is not valid UTF-8, which is how the name reads as text; any other path as it is.
    /// The key of the file stays the name as written; only matching reads this form, so a glob such as <c>src/**</c> applies to <c>"src/bad\377.js"</c>.
    /// </summary>
    public static string DisplayForm(string path)
    {
        if (IsLossy(path))
            return Utf8.GetString(Decode(path));
        return IsLookalike(path) ? path[1..] : path;
    }

    /// <summary>
    /// The key of a file whose real name, valid UTF-8, reads as a name kept as written (<see cref="IsLossy"/>): a name that starts and ends with a double
    /// quote and holds escapes that do not form text, such as <c>"\377"</c> with its quotes and backslash. Such a name is keyed with a <c>/</c> in front,
    /// <c>/"\377"</c>: git never writes a path that starts with <c>/</c>, so the key is never another file's name, and the file whose name holds the byte
    /// 0xFF keeps <c>"\377"</c>. Any other name is returned as it is.
    /// </summary>
    public static string KeyOfValidName(string name) => IsLossy(name) ? "/" + name : name;

    /// <summary>True for a key made by <see cref="KeyOfValidName"/>: a <c>/</c> and then a name that reads as a name kept as written.</summary>
    public static bool IsLookalike(string path) => path.Length > 1 && path[0] == '/' && IsLossy(path[1..]);

    /// <summary>
    /// Every reading of a path that a glob may match: the path itself; for a name kept as written (<see cref="IsLossy"/>), also its text form
    /// (<see cref="DisplayForm"/>); and for a key made by <see cref="KeyOfValidName"/>, also the real name and the text form that name had when it was
    /// read as a name kept as written. A glob that selects matches any reading; a glob that hides must match every one.
    /// </summary>
    public static IReadOnlyList<string> Readings(string path)
    {
        if (IsLossy(path))
            return [path, DisplayForm(path)];
        return IsLookalike(path) ? [path, path[1..], Utf8.GetString(Decode(path[1..]))] : [path];
    }

    // A name decoded from a quoted token that is valid UTF-8 (the token itself is not kept as written) keeps its own key when it reads as one kept as written.
    private static string? FromValidToken(string token, string? path) =>
        path != null && !IsLossy(token) ? KeyOfValidName(path) : path;

    /// <summary>
    /// The name whose bytes are <paramref name="name"/>, in git's C-quoted form with every byte quoted that git quotes when <c>core.quotePath</c> is on
    /// (git's <c>quote_c_style</c>): in double quotes, <c>\"</c> and <c>\\</c> for a quote and a backslash, <c>\a \b \t \n \v \f \r</c> for those control
    /// characters, and three octal digits for any other byte below 0x20, for 0x7F and for every byte above it. Every other byte is written as it is.
    /// The result is always quoted; the host uses it for a name that is not valid UTF-8, so the name keeps every byte and reads as <see cref="IsLossy"/>.
    /// </summary>
    public static string QuoteBytes(ReadOnlySpan<byte> name)
    {
        var sb = new StringBuilder(name.Length + 2);
        sb.Append('"');
        foreach (var b in name)
            AppendQuoted(sb, b);
        return sb.Append('"').ToString();
    }

    private static void AppendQuoted(StringBuilder sb, byte b)
    {
        var letter = EscapeLetter(b);
        if (letter != '\0')
            sb.Append('\\').Append(letter);
        else if (b < 0x20 || b >= 0x7F)
            sb.Append('\\').Append((char)('0' + (b >> 6))).Append((char)('0' + ((b >> 3) & 7))).Append((char)('0' + (b & 7)));
        else
            sb.Append((char)b);
    }

    // The letter of git's one-character escape for a byte, or '\0' when it has none.
    private static char EscapeLetter(byte b) => b switch
    {
        (byte)'"' => '"',
        (byte)'\\' => '\\',
        7 => 'a',
        8 => 'b',
        9 => 't',
        10 => 'n',
        11 => 'v',
        12 => 'f',
        13 => 'r',
        _ => '\0',
    };

    /// <summary>
    /// The bytes of a quoted name in which each character stands for one byte (<see cref="Latin1"/>), as git writes a name with <c>core.quotePath</c>
    /// off: escapes are read, and every other character is its own byte. The text must be in double quotes.
    /// </summary>
    internal static byte[] DecodeBytes(string quoted) => Decode(quoted, Latin1);

    /// <summary>The bytes of a name kept as git wrote it (<see cref="IsLossy"/>): escapes read, and the text between them as UTF-8. The text must be in double quotes.</summary>
    internal static byte[] NameBytes(string quoted) => Decode(quoted);

    private static bool IsQuoted(string text) => text.Length >= 2 && text[0] == '"' && text[^1] == '"';

    // True when the bytes are valid UTF-8: decoding and encoding them again gives the same bytes.
    private static bool IsUtf8(byte[] bytes) => Utf8.GetBytes(Utf8.GetString(bytes)).AsSpan().SequenceEqual(bytes);

    // The bytes of a quoted name, escapes read; the text must be quoted (IsQuoted). Text between escapes is written with the given encoding.
    private static byte[] Decode(string text, Encoding? encoding = null)
    {
        var plain = encoding ?? Utf8;
        var bytes = new List<byte>(text.Length);
        var end = text.Length - 1;
        var i = 1;
        while (i < end)
        {
            var slash = text.IndexOf('\\', i, end - i);
            var stop = slash < 0 ? end : slash;
            if (stop > i)
                bytes.AddRange(plain.GetBytes(text.ToCharArray(i, stop - i)));
            if (slash < 0)
                break;
            i = slash + 1 + ReadEscape(text, slash + 1, end, bytes);
        }
        return bytes.ToArray();
    }

    // Appends the bytes of the escape that starts at text[start] (after the backslash) and returns the characters it used after the backslash.
    private static int ReadEscape(string text, int start, int end, List<byte> bytes)
    {
        if (start + 2 < end && text[start] is >= '0' and <= '3' && IsOctal(text[start + 1]) && IsOctal(text[start + 2]))
        {
            bytes.Add((byte)((text[start] - '0') * 64 + (text[start + 1] - '0') * 8 + (text[start + 2] - '0')));
            return 3;
        }
        var b = start < end ? Escaped(text[start]) : -1;
        if (b >= 0)
        {
            bytes.Add((byte)b);
            return 1;
        }
        // Not an escape git writes: the backslash stays, and the character after it is read as ordinary text.
        bytes.Add((byte)'\\');
        return 0;
    }

    // The byte a one-character C escape stands for, or -1.
    private static int Escaped(char c) => c switch
    {
        '"' => '"',
        '\\' => '\\',
        'a' => 7,
        'b' => 8,
        't' => 9,
        'n' => 10,
        'v' => 11,
        'f' => 12,
        'r' => 13,
        _ => -1,
    };

    private static bool IsOctal(char c) => c is >= '0' and <= '7';

    /// <summary>The index of the closing quote of the C-quoted text that starts at <paramref name="start"/>, or -1.</summary>
    public static int QuotedEnd(string text, int start)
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

    /// <summary>
    /// A path read from git output in the form the host keys it: a leading <c>./</c> goes, and nothing else changes. Git writes <c>/</c> between
    /// folders on every platform, so a backslash is part of a file name (<c>src\x.js</c> and <c>src/x.js</c> are two files), and so is a trailing space.
    /// </summary>
    public static string Normalise(string path)
    {
        var p = path;
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p;
    }

    /// <summary>
    /// The one name in <paramref name="names"/> that holds a backslash and reads as <paramref name="path"/> with backslashes as <c>/</c>, ignoring case,
    /// or null when there is none or more than one (<see cref="BackslashTwinsOf"/>). It maps a path from a source that reads a backslash as a folder
    /// separator (a SARIF location) back to the git name of a changed file.
    /// </summary>
    public static string? SlashFormOf(IEnumerable<string> names, string path)
    {
        var twins = BackslashTwinsOf(names, path);
        return twins.Count == 1 ? twins[0] : null;
    }

    /// <summary>
    /// Every name in <paramref name="names"/> that holds a backslash and reads as <paramref name="path"/> with backslashes as <c>/</c>, ignoring case,
    /// in the order given: the backslash twins of <paramref name="path"/>. For <c>src/config.js</c> that is <c>src\config.js</c>, for example.
    /// </summary>
    public static List<string> BackslashTwinsOf(IEnumerable<string> names, string path) =>
        names.Where(name => name.Contains('\\') && string.Equals(name.Replace('\\', '/'), path, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// The path of a <c>---</c> or <c>+++</c> header, given the text after <c>"--- "</c> or <c>"+++ "</c>, decoded and without <paramref name="prefix"/>
    /// (<c>a/</c> or <c>b/</c>), or null for <c>/dev/null</c> or an empty header. A trailing carriage return goes. Git ends a name that holds a space
    /// with a tab, and other tools put a timestamp after a tab, so an unquoted path ends at the first tab and keeps its spaces, a trailing space
    /// included; without a tab the text is trimmed. A quoted path ends at its closing quote. Backslashes and a leading <c>./</c> are left to the caller.
    /// </summary>
    public static string? HeaderPath(string header, string prefix)
    {
        var text = header.TrimEnd('\r');
        var token = text;
        if (text.StartsWith('"') && QuotedEnd(text, 0) is var close and > 0)
            text = Unquote(token = text[..(close + 1)]);
        else
        {
            var tab = text.IndexOf('\t');
            text = tab >= 0 ? text[..tab] : text.Trim();
        }
        if (text.Length == 0 || text == "/dev/null")
            return null;
        text = WithoutPrefix(text, prefix);
        return text.Length == 0 ? null : FromValidToken(token, text);
    }

    // The path without a leading prefix (a/ or b/). A name kept as written (IsLossy) loses the prefix inside its quotes, so it reads the same
    // in a "+++" header, a "diff --git" line and a "rename to" line, which has no prefix.
    private static string WithoutPrefix(string path, string prefix)
    {
        if (path.StartsWith(prefix, StringComparison.Ordinal))
            return path[prefix.Length..];
        return IsLossy(path) && string.CompareOrdinal(path, 1, prefix, 0, prefix.Length) == 0 ? "\"" + path[(1 + prefix.Length)..] : path;
    }

    /// <summary>
    /// The new path of a <c>+++</c> header, given the text after <c>"+++ "</c>, keyed as <see cref="UnifiedDiffLines"/> keys it: read by
    /// <see cref="HeaderPath"/> (a quoted name decoded, or kept as written when it is not valid UTF-8; an unquoted name up to a tab), without its
    /// <c>b/</c> prefix and a leading <c>./</c> (<see cref="Normalise"/>). Null for <c>/dev/null</c> or an empty header.
    /// </summary>
    public static string? NewHeaderPath(string header) =>
        HeaderPath(header, "b/") is { } path && Normalise(path) is { Length: > 0 } normalised ? normalised : null;

    /// <summary>
    /// The path of a <c>rename from</c>, <c>rename to</c>, <c>copy from</c> or <c>copy to</c> line, given the text after the keyword: decoded when quoted,
    /// otherwise as written (a trailing space is part of the name); a trailing carriage return goes. Null when empty.
    /// </summary>
    public static string? LinePath(string text)
    {
        var token = text.TrimEnd('\r');
        var path = Unquote(token);
        return path.Length == 0 ? null : FromValidToken(token, path);
    }

    /// <summary>
    /// The old and new paths of a <c>diff --git</c> line, given the text after <c>"diff --git "</c>, decoded and without their <c>a/</c> and <c>b/</c>
    /// prefixes. Git quotes each side on its own, so either side, both or neither may be quoted. Two unquoted sides are split at the middle when they
    /// name the same path, the only split that is not ambiguous when a path holds <c>" b/"</c>, and otherwise at the last <c>" b/"</c>. A side that cannot
    /// be read is null.
    /// </summary>
    public static (string? Old, string? New) GitHeaderPaths(string rest) =>
        SplitGitHeader(rest.TrimEnd('\r')) is { } sides ? (Side(sides.Left, "a/"), Side(sides.Right, "b/")) : (null, null);

    // One side of a "diff --git" line, decoded, without its prefix, keyed as KeyOfValidName keys a decoded name.
    private static string? Side(string token, string prefix) => FromValidToken(token, Strip(Unquote(token), prefix));

    /// <summary>
    /// The two sides of the text after <c>"diff --git "</c>, each as written (quoted or not, prefix included), split as <see cref="GitHeaderPaths"/>
    /// splits them, or null when the line cannot be read. The text is the left side, one space, then the right side.
    /// </summary>
    internal static (string Left, string Right)? SplitGitHeader(string text)
    {
        if (text.StartsWith('"'))
        {
            var end = QuotedEnd(text, 0);
            if (end < 0 || end + 2 >= text.Length || text[end + 1] != ' ')
                return null;
            return (text[..(end + 1)], text[(end + 2)..]);
        }
        if (QuotedRightStart(text) is var start and > 0)
            return (text[..(start - 1)], text[start..]);
        return SplitUnquoted(text, out var left, out var right) ? (left, right) : null;
    }

    // The index of a quoted new side ("b/...") that runs to the end of the text after an unquoted old side, or -1.
    private static int QuotedRightStart(string text)
    {
        if (!text.EndsWith('"'))
            return -1;
        var at = text.IndexOf(" \"b/", StringComparison.Ordinal);
        while (at >= 0)
        {
            if (QuotedEnd(text, at + 1) == text.Length - 1)
                return at + 1;
            at = text.IndexOf(" \"b/", at + 1, StringComparison.Ordinal);
        }
        return -1;
    }

    private static bool SplitUnquoted(string text, out string left, out string right)
    {
        var half = (text.Length - 1) / 2;
        if (text.Length >= 7 && text.Length % 2 == 1 && text[half] == ' ' && text.StartsWith("a/", StringComparison.Ordinal)
            && string.Equals(text[2..half], text[(half + 3)..], StringComparison.Ordinal) && text[(half + 1)..].StartsWith("b/", StringComparison.Ordinal))
        {
            left = text[..half];
            right = text[(half + 1)..];
            return true;
        }
        var split = text.LastIndexOf(" b/", StringComparison.Ordinal);
        left = split < 0 ? "" : text[..split];
        right = split < 0 ? "" : text[(split + 1)..];
        return split >= 0;
    }

    // The path without its prefix, or null when it does not start with the prefix or holds nothing after it.
    private static string? Strip(string path, string prefix) =>
        WithoutPrefix(path, prefix) is { Length: > 0 } stripped && stripped.Length < path.Length ? stripped : null;
}
