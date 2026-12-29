// Tells which characters of one line of source code sit inside a string literal, so the callers and operators line does not take text in a string for
// code that reads an environment variable.

using System;
using System.Collections.Generic;
using System.Linq;
using ReviewHost.Core;

namespace ReviewHost.Skills;

/// <summary>
/// Reads one line of source code and marks the characters that sit inside a string literal, by the string forms of the language of the file:
/// <list type="bullet">
/// <item>Every language: double and single quotes, with a backslash that escapes the next character.</item>
/// <item>C#: verbatim strings (<c>@"…"</c>, no escapes, <c>""</c> is a quote), raw strings (<c>"""…"""</c>, no escapes), and the holes of interpolated
/// strings (<c>{…}</c> after <c>$</c>, <c>{{</c> being a plain brace; after <c>$$</c> a hole opens with <c>{{</c>).</item>
/// <item>Python: triple quotes, prefixes such as <c>r</c>, <c>b</c> and <c>f</c>, and the <c>{…}</c> holes of an f-string.</item>
/// <item>JavaScript and TypeScript: backtick templates with <c>${…}</c> holes. Go: backtick raw strings, with no escapes.</item>
/// <item>Rust: raw strings (<c>r"…"</c>, <c>r#"…"#</c>), and a single quote only as a character literal (<c>'"'</c>, <c>'\n'</c>), because it also
/// starts a lifetime such as <c>'a</c>. Ruby: <c>#{…}</c> holes in double quotes and backticks. Java: text blocks (<c>"""</c>).</item>
/// </list>
/// A file of any other language, such as Kotlin or Groovy, gets no mask. Block comments (<c>/* … */</c>) are skipped, and a line comment (<c>//</c>, or <c>#</c> in Python and Ruby) ends the scan. The holes of an
/// interpolated string are code. A line is read on its own, so the scan cannot see a string that opens on an earlier line.
/// <see cref="StringMask"/> therefore never masks a line that uses a string form that can run over several lines, and gives a mask only for a line
/// that ends back in code with every string and block comment closed; any other line gets none, so every read on it counts.
/// </summary>
internal sealed class SourceStringScan
{
    private enum Language { Other, CSharp, Python, Script, Go, Rust, Ruby, Java }

    // An open string, with the text that closes it, whether a backslash escapes, whether a doubled closing quote is a quote (C# verbatim), the text
    // that opens a hole (or null), with whether a doubled hole opener is plain text, and whether the string form can run over several lines; or a hole,
    // with its brace depth (Closer null).
    private sealed record Frame(string? Closer, bool Escapes = true, bool DoubledQuote = false, string? Hole = null, bool DoubledHole = false, bool Spans = false)
    {
        public int Depth { get; set; }
        public bool IsString => Closer != null;
    }

    private readonly string _code;
    private readonly Language _language;
    private readonly bool[] _mask;
    private readonly Stack<Frame> _stack = new();
    private bool _open;
    private bool _spans;
    private int _i;

    private SourceStringScan(string code, Language language)
    {
        _code = code;
        _language = language;
        _mask = new bool[code.Length];
    }

    /// <summary>
    /// For each character of <paramref name="code"/>, true when it sits inside a string literal of the language of <paramref name="file"/>; null when
    /// the scan does not know the language, the line is longer than <see cref="SafeFileReader.MaxLineLength"/>, the line opens or closes a string form
    /// that can run over several lines (a JavaScript or TypeScript template, a Go raw string, a Python triple-quoted string, a C# verbatim or raw
    /// string, a Java text block, and any Rust or Ruby string), or the line does not end back in code with every string and block comment closed. On
    /// such a line a string may have opened on an earlier line, so its strings cannot be told apart from its code.
    /// </summary>
    public static bool[]? StringMask(string code, string file) =>
        LanguageOf(file) is var language && language != Language.Other && code.Length <= SafeFileReader.MaxLineLength
            ? new SourceStringScan(code, language).Run()
            : null;

    private bool[]? Run()
    {
        while (_i < _code.Length && !_open)
        {
            if (_stack.TryPeek(out var top) && top.IsString)
                StepInString(top);
            else
                StepInCode(top);
        }
        return _open || _spans || _stack.Count > 0 ? null : _mask;
    }

    // One step inside a string: an escape, the closing text, a hole that opens, or one plain character.
    private void StepInString(Frame frame)
    {
        var start = _i;
        if (frame.Escapes && At("\\"))
            _i += 2;
        else if (At(frame.Closer!))
            Close(frame);
        else if (frame.Hole != null && At(frame.Hole))
            OpenHole(frame);
        else
            _i++;
        for (var k = start; k < Math.Min(_i, _code.Length); k++)
            _mask[k] = true;
    }

    private void Close(Frame frame)
    {
        if (frame.DoubledQuote && At(frame.Closer! + frame.Closer!))
        {
            _i += frame.Closer!.Length * 2;
            return;
        }
        _i += frame.Closer!.Length;
        _stack.Pop();
    }

    private void OpenHole(Frame frame)
    {
        if (frame.DoubledHole && At(frame.Hole + frame.Hole))
        {
            _i += frame.Hole!.Length * 2;
            return;
        }
        _i += frame.Hole!.Length;
        _stack.Push(new Frame(null));
    }

    // One step of code, at the top level or inside a hole: a brace of a hole, a comment, a string that opens, or one plain character.
    private void StepInCode(Frame? hole)
    {
        if (hole != null && StepHoleBrace(hole))
            return;
        if (SkipComment())
            return;
        var length = 0;
        var frame = OpenString(ref length);
        if (frame != null)
        {
            _stack.Push(frame);
            _spans |= frame.Spans;
        }
        // A run of characters that opens no string (such as $$$ in C#) is passed over at once.
        _i += Math.Max(1, length);
    }

    // A brace inside a hole: { goes one deeper, and } closes the hole at depth 0. True when the character was such a brace.
    private bool StepHoleBrace(Frame hole)
    {
        var c = _code[_i];
        if (c == '{')
            hole.Depth++;
        else if (c == '}' && hole.Depth == 0)
            _stack.Pop();
        else if (c == '}')
            hole.Depth--;
        else
            return false;
        _i++;
        return true;
    }

    // A block comment is skipped (one that does not close leaves the line open); a line comment ends the scan. True when a comment starts here.
    private bool SkipComment()
    {
        if (_language is Language.Python or Language.Ruby)
        {
            if (_code[_i] != '#')
                return false;
            _i = _code.Length;
            return true;
        }
        if (At("//"))
            _i = _code.Length;
        else if (At("/*"))
            SkipBlockComment();
        else
            return false;
        return true;
    }

    private void SkipBlockComment()
    {
        var end = _code.IndexOf("*/", _i + 2, StringComparison.Ordinal);
        _open = end < 0;
        _i = end < 0 ? _code.Length : end + 2;
    }

    // The string that opens at the current character in the language of the file, with the length of its opening text, or null.
    private Frame? OpenString(ref int length) => _language switch
    {
        Language.CSharp => CSharpString(ref length),
        Language.Python => PythonString(ref length),
        Language.Rust => RustString(ref length),
        Language.Java when At("\"\"\"") => Opened(ref length, 3, new Frame("\"\"\"", Spans: true)),
        _ => QuoteString(ref length)
    };

    // A double or single quote, or a backtick: a template with ${ holes in JavaScript and TypeScript, a raw string in Go, #{ holes in Ruby.
    private Frame? QuoteString(ref int length)
    {
        var c = _code[_i];
        var ruby = _language == Language.Ruby;
        if (c == '"')
            return Opened(ref length, 1, new Frame("\"", Hole: ruby ? "#{" : null, Spans: ruby));
        if (c == '\'')
            return Opened(ref length, 1, new Frame("'", Spans: ruby));
        if (c != '`' || _language == Language.Java)
            return null;
        if (_language == Language.Go)
            return Opened(ref length, 1, new Frame("`", Escapes: false, Spans: true));
        return Opened(ref length, 1, new Frame("`", Hole: ruby ? "#{" : "${", Spans: true));
    }

    // C#: $ and @ before a quote, a raw string of three or more quotes, a verbatim string, or a character literal.
    private Frame? CSharpString(ref int length)
    {
        var j = _i;
        var dollars = Count(ref j, '$');
        var verbatim = j < _code.Length && _code[j] == '@';
        if (verbatim)
        {
            j++;
            dollars += Count(ref j, '$');
        }
        var quotes = Count(ref j, '"');
        if (quotes == 0)
            return CSharpNoString(ref length, j, dollars == 0 && !verbatim);
        var hole = dollars == 0 ? null : new string('{', dollars);
        if (quotes >= 3)
            return Opened(ref length, j - _i, new Frame(new string('"', quotes), Escapes: false, Hole: hole, Spans: true));
        // Two quotes are an empty string; open on the first and let the second close it.
        length = j - _i - quotes + 1;
        return new Frame("\"", Escapes: !verbatim, DoubledQuote: verbatim, Hole: hole, DoubledHole: dollars == 1, Spans: verbatim);
    }

    // No C# string opens here: a character literal, or a run of $ and @ that opens nothing, which is passed over whole so a long run costs one pass.
    private Frame? CSharpNoString(ref int length, int end, bool plain)
    {
        if (plain && _code[_i] == '\'')
            return Opened(ref length, 1, new Frame("'"));
        length = end - _i;
        return null;
    }

    // Python: up to two prefix letters (r, b, u, f) before a quote, and triple quotes; an f prefix gives { holes, {{ being a plain brace.
    private Frame? PythonString(ref int length)
    {
        // A prefix letter at the end of a name, as in elif or buf, starts nothing; a quote always opens.
        if (_code[_i] is not ('"' or '\'') && _i > 0 && (char.IsLetterOrDigit(_code[_i - 1]) || _code[_i - 1] == '_'))
            return null;
        var j = _i;
        while (j < _code.Length && j - _i < 2 && "rRbBuUfF".Contains(_code[j]))
            j++;
        if (j >= _code.Length || _code[j] is not ('"' or '\''))
            return null;
        var quote = _code[j].ToString();
        var closer = _code.AsSpan(j).StartsWith(quote + quote + quote) ? quote + quote + quote : quote;
        var f = _code[_i..j].Contains('f', StringComparison.OrdinalIgnoreCase);
        return Opened(ref length, j - _i + closer.Length, new Frame(closer, Hole: f ? "{" : null, DoubledHole: f, Spans: closer.Length == 3));
    }

    // Rust: a raw string (r"…", r#"…"#, also after b), a byte or plain string, or a character literal; any other single quote starts a lifetime.
    private Frame? RustString(ref int length)
    {
        var j = _i;
        if (At("b"))
            j++;
        if (j < _code.Length && _code[j] == 'r' && (_i == 0 || !char.IsLetterOrDigit(_code[_i - 1])))
        {
            j++;
            var hashes = Count(ref j, '#');
            if (j < _code.Length && _code[j] == '"')
                return Opened(ref length, j - _i + 1, new Frame("\"" + new string('#', hashes), Escapes: false, Spans: true));
        }
        if (_code[_i] == '"')
            return Opened(ref length, 1, new Frame("\"", Spans: true));
        var charLiteral = _code[_i] == '\'' && (At("'\\") || (_i + 2 < _code.Length && _code[_i + 2] == '\''));
        return charLiteral ? Opened(ref length, 1, new Frame("'")) : null;
    }

    private static Frame Opened(ref int length, int opener, Frame frame)
    {
        length = opener;
        return frame;
    }

    private int Count(ref int j, char c)
    {
        var start = j;
        while (j < _code.Length && _code[j] == c)
            j++;
        return j - start;
    }

    private bool At(string text) => _code.AsSpan(_i).StartsWith(text, StringComparison.Ordinal);

    private static readonly (string[] Extensions, Language Language)[] Extensions =
    [
        ([".cs"], Language.CSharp),
        ([".py"], Language.Python),
        ([".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".mts", ".cts"], Language.Script),
        ([".go"], Language.Go),
        ([".rs"], Language.Rust),
        ([".rb"], Language.Ruby),
        ([".java"], Language.Java)
    ];

    private static Language LanguageOf(string file) =>
        Extensions.FirstOrDefault(e => e.Extensions.Any(x => file.EndsWith(x, StringComparison.OrdinalIgnoreCase))).Language;
}
