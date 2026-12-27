using System.Text;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// The names a Python module lists in <c>__all__</c>, its public interface for <c>from module import *</c>. The list is used only when every use of
/// <c>__all__</c> is a plain assignment read in full: <c>__all__ = [...]</c> or <c>(...)</c> (with or without a type annotation) at the start of a
/// line, holding only string literals separated by commas, with nothing after it on its line. Any other use of <c>__all__</c> anywhere in the code
/// (<c>+=</c>, <c>.append(...)</c>, <c>.extend(...)</c>, <c>del __all__</c>, <c>globals()["__all__"]</c>, <c>[...] + other</c>, one inside a block or
/// after another statement on its line), a bracket that does not balance, two string literals with no comma between them (which Python joins into one
/// name), a leading comma or two commas in a row, a single string in parentheses with no comma, such as <c>('a')</c> (a string, not a tuple), a
/// string with an escape, or a triple-quoted string inside the list leaves the list unknown, so the file keeps all its names. Comments, and
/// triple-quoted strings (such as docstrings) outside the list, are ignored.
/// </summary>
internal static class PythonAllNames
{
    // A plain assignment to __all__ at the start of a line, up to its opening bracket.
    private static readonly Regex Start = new(
        @"\G__all__[ \t]*(?::[^=\n]*)?=[ \t]*([\[(])",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // Every use of the name __all__ in the code, strings included, so no statement on it is missed.
    private static readonly Regex AnyUse = new(@"(?<![A-Za-z0-9_])__all__(?![A-Za-z0-9_])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // What a triple-quoted string leaves in the code: this mark, then spaces. It is no name and no bracket, so a list that holds one is not read.
    private const char BlankedString = '\0';

    // What a string literal of the list stands for while the separators between literals are checked.
    private const char LiteralMark = '\u0001';

    // The literal marks and commas of a valid list or tuple: none, or literals with one comma between each two and an optional trailing comma.
    private static readonly Regex SeparatedLiterals = new(
        @"\A(?:\u0001(?:,\u0001)*,?)?\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // One string literal with no prefix and no escape: 'name' or "name".
    private static readonly Regex Literal = new(
        @"'([^'\\\n]*)'|""([^""\\\n]*)""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The names of the file's <c>__all__</c>, read safely from the checkout; null when it has none, or none that can be read for sure.</summary>
    public static HashSet<string>? Read(string repoRoot, string relativePath)
    {
        var file = SafeFileReader.ReadText(repoRoot, relativePath);
        return file.Status == SafeReadStatus.Ok ? Parse(file.Text) : null;
    }

    /// <summary>The names of <c>__all__</c> in Python source text; null when there is no <c>__all__</c>, or any statement on it cannot be read for sure.</summary>
    public static HashSet<string>? Parse(string source)
    {
        var code = Blank(source);
        HashSet<string>? names = null;
        foreach (Match use in AnyUse.Matches(code))
        {
            if (use.Index > 0 && code[use.Index - 1] != '\n')
                return null;
            if (!TryReadStatement(code, use.Index, out var listed))
                return null;
            names ??= new HashSet<string>(StringComparer.Ordinal);
            names.UnionWith(listed);
        }
        return names;
    }

    // One plain assignment to __all__ at index, read in full: its literal names, or false when it is anything else.
    private static bool TryReadStatement(string code, int index, out List<string> listed)
    {
        listed = [];
        var start = Start.Match(code, index);
        if (!start.Success)
            return false;
        var open = start.Groups[1].Value[0];
        var bodyStart = start.Index + start.Length;
        var close = code.IndexOfAny(['[', ']', '(', ')', '{', '}'], bodyStart);
        if (close < 0 || code[close] != (open == '[' ? ']' : ')'))
            return false;
        var body = code[bodyStart..close];
        if (!IsCommaSeparatedLiterals(body, open == '('))
            return false;
        if (!RestOfLineIsEmpty(code, close + 1))
            return false;
        listed.AddRange(Literal.Matches(body).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
        return true;
    }

    // True when the body holds only string literals, one comma between each two and at most one after the last: no leading comma and no two
    // commas in a row. Python joins literals with no comma between them into one string, so 'create_' 'order' is the one name create_order, and
    // such a list is not read. In parentheses a literal with no comma after it, such as ('a'), is a string and not a tuple; an empty () is a tuple.
    private static bool IsCommaSeparatedLiterals(string body, bool parenthesised)
    {
        var tokens = string.Concat(Literal.Replace(body, LiteralMark.ToString()).Where(c => !char.IsWhiteSpace(c)));
        if (parenthesised && tokens.Length > 0 && !tokens.Contains(','))
            return false;
        return SeparatedLiterals.IsMatch(tokens);
    }

    private static bool RestOfLineIsEmpty(string code, int i)
    {
        var end = code.IndexOf('\n', i);
        return string.IsNullOrWhiteSpace(end < 0 ? code[i..] : code[i..end]);
    }

    /// <summary>
    /// The source with comments replaced by spaces, and each triple-quoted string by one <see cref="BlankedString"/> mark and spaces (line breaks
    /// kept), so neither can be read as a statement or a bracket, and a list that holds such a string is not read. Single-line strings are kept as
    /// they are: they hold the names.
    /// </summary>
    internal static string Blank(string source)
    {
        var text = new StringBuilder(source.Length);
        var i = 0;
        while (i < source.Length)
            i = BlankNext(source, i, text);
        return text.ToString();
    }

    // Copies or blanks the token at i, and returns the index after it.
    private static int BlankNext(string source, int i, StringBuilder text)
    {
        var c = source[i];
        if (c == '#')
            return BlankUntil(source, i, source.IndexOf('\n', i), text);
        if ((c == '"' || c == '\'') && string.CompareOrdinal(source, i, new string(c, 3), 0, 3) == 0)
        {
            var end = source.IndexOf(new string(c, 3), i + 3, StringComparison.Ordinal);
            text.Append(BlankedString);
            return BlankUntil(source, i + 1, end < 0 ? -1 : end + 3, text);
        }
        if (c == '"' || c == '\'')
            return CopyString(source, i, c, text);
        text.Append(c);
        return i + 1;
    }

    // Replaces source[i..end) with spaces, keeping line breaks; end -1 is the end of the text.
    private static int BlankUntil(string source, int i, int end, StringBuilder text)
    {
        var stop = end < 0 ? source.Length : end;
        for (var j = i; j < stop; j++)
            text.Append(source[j] == '\n' ? '\n' : ' ');
        return stop;
    }

    // Copies a single-line string literal as it is, its escapes included, so a quote or # inside it ends nothing.
    private static int CopyString(string source, int i, char quote, StringBuilder text)
    {
        var j = i + 1;
        while (j < source.Length && source[j] != quote && source[j] != '\n')
            j += source[j] == '\\' ? 2 : 1;
        var stop = Math.Min(j + 1, source.Length);
        text.Append(source, i, stop - i);
        return stop;
    }
}
