namespace ReviewHost.Tests.Core;

/// <summary>
/// Marks which characters of C# source text are code and which are inside a comment or a literal, so that a source scan can leave out text that only
/// looks like code. It reads <c>//</c> and <c>/* */</c> comments, string literals (also with <c>$</c> or <c>@</c> in front, verbatim strings with
/// <c>""</c> for a quote, and raw strings of three or more quotes with no <c>@</c> in front) and character literals such as <c>'"'</c>. It is a small lexer for the scan, not a
/// C# parser: it does not read code inside an interpolation hole (<c>{...}</c>) as code.
/// </summary>
internal static class CSharpCodeMask
{
    /// <summary>One entry per character of <paramref name="text"/>: true when the character is code, false inside a comment or a literal.</summary>
    public static bool[] Of(string text)
    {
        var code = new bool[text.Length];
        var i = 0;
        while (i < text.Length)
        {
            var end = EndOfNonCode(text, i);
            if (end == i)
                code[i++] = true;
            else
                i = end;
        }
        return code;
    }

    /// <summary>The index just after the comment or literal that starts at <paramref name="i"/>, or <paramref name="i"/> itself when code starts there.</summary>
    private static int EndOfNonCode(string text, int i)
    {
        if (StartsWith(text, i, "//"))
            return Found(text.IndexOf('\n', i), text.Length);
        if (StartsWith(text, i, "/*"))
            return Found(text.IndexOf("*/", i + 2, StringComparison.Ordinal), text.Length, 2);
        if (text[i] == '\'')
            return EndOfQuoted(text, i + 1, '\'');
        return EndOfString(text, i);
    }

    /// <summary>The end of a string literal that starts at <paramref name="i"/> with its <c>$</c> and <c>@</c> prefix, or <paramref name="i"/> when none does.</summary>
    private static int EndOfString(string text, int i)
    {
        var quote = i;
        while (quote < text.Length && text[quote] is '$' or '@')
            quote++;
        if (quote >= text.Length || text[quote] != '"')
            return i;
        var verbatim = text.AsSpan(i, quote - i).Contains('@');
        var quotes = RunOf(text, quote, '"');
        // A raw string cannot have @ in front, so @"""" is a verbatim string that holds one quote mark, not the start of a raw string.
        if (quotes >= 3 && !verbatim)
            return Found(text.IndexOf(new string('"', quotes), quote + quotes, StringComparison.Ordinal), text.Length, quotes);
        return verbatim ? EndOfVerbatim(text, quote + 1) : EndOfQuoted(text, quote + 1, '"');
    }

    /// <summary>The end of a regular string or character literal: a backslash escapes the next character, and a line break ends an unclosed one.</summary>
    private static int EndOfQuoted(string text, int from, char close)
    {
        for (var j = from; j < text.Length; j++)
        {
            if (text[j] == '\\')
                j++;
            else if (text[j] == close)
                return j + 1;
            else if (text[j] == '\n')
                return j;
        }
        return text.Length;
    }

    /// <summary>The end of a verbatim string, where <c>""</c> is a quote inside it and a line break does not end it.</summary>
    private static int EndOfVerbatim(string text, int from)
    {
        for (var j = from; j < text.Length; j++)
        {
            if (text[j] != '"')
                continue;
            if (j + 1 < text.Length && text[j + 1] == '"')
                j++;
            else
                return j + 1;
        }
        return text.Length;
    }

    private static bool StartsWith(string text, int i, string token) => string.CompareOrdinal(text, i, token, 0, token.Length) == 0;

    private static int RunOf(string text, int i, char c)
    {
        var j = i;
        while (j < text.Length && text[j] == c)
            j++;
        return j - i;
    }

    private static int Found(int index, int notFound, int length = 0) => index < 0 ? notFound : index + length;
}
