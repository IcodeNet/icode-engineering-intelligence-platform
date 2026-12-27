using System.Text;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// The names a Python module lists in <c>__all__</c>, its public interface for <c>from module import *</c>. The list is used only when every
/// statement that sets or changes <c>__all__</c> is read in full: <c>__all__ = [...]</c> or <c>(...)</c> (with or without a type annotation),
/// <c>__all__ += [...]</c> and <c>__all__.extend([...])</c> at module level, each holding only string literals, with nothing after it on its line.
/// Any other statement on <c>__all__</c> (<c>+= other</c>, <c>.append(...)</c>, <c>[...] + other</c>, one inside a block), a bracket that does not
/// balance, or a string with an escape leaves the list unknown, so the file keeps all its names. Comments and the text of triple-quoted strings
/// (such as docstrings) are ignored.
/// </summary>
internal static class PythonAllNames
{
    // A statement on __all__ at the start of a line, up to its opening bracket.
    private static readonly Regex Start = new(
        @"\G__all__[ \t]*(?:(?::[^=\n]*)?=|\+=|\.extend\()[ \t]*([\[(])",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // Any line whose code starts with __all__, at module level or indented, so no statement on it is missed.
    private static readonly Regex AnyUse = new(@"^[ \t]*__all__\b", RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(1));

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
            if (use.Value.StartsWith(' ') || use.Value.StartsWith('\t'))
                return null;
            if (!TryReadStatement(code, use.Index, out var listed))
                return null;
            names ??= new HashSet<string>(StringComparer.Ordinal);
            names.UnionWith(listed);
        }
        return names;
    }

    // One module-level statement on __all__ at index, read in full: its literal names, or false when it is anything else.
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
        if (!string.IsNullOrWhiteSpace(Literal.Replace(body, "").Replace(",", "")))
            return false;
        var after = close + 1;
        if (start.Value.Contains(".extend(", StringComparison.Ordinal))
        {
            after = SkipSpaces(code, after);
            if (after >= code.Length || code[after] != ')')
                return false;
            after++;
        }
        if (!RestOfLineIsEmpty(code, after))
            return false;
        listed.AddRange(Literal.Matches(body).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
        return true;
    }

    private static int SkipSpaces(string code, int i)
    {
        while (i < code.Length && (code[i] == ' ' || code[i] == '\t'))
            i++;
        return i;
    }

    private static bool RestOfLineIsEmpty(string code, int i)
    {
        var end = code.IndexOf('\n', i);
        return string.IsNullOrWhiteSpace(end < 0 ? code[i..] : code[i..end]);
    }

    /// <summary>
    /// The source with comments and the text of triple-quoted strings replaced by spaces (line breaks kept), so neither can be read as a statement
    /// or a bracket. Single-line strings are kept as they are: they hold the names.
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
            return BlankUntil(source, i, end < 0 ? -1 : end + 3, text);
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
