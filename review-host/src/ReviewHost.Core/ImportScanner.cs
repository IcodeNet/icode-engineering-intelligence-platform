using System.Text;

namespace ReviewHost.Core;

/// <summary>The kinds of token <see cref="ImportScanner"/> produces. Comments and whitespace produce none.</summary>
internal enum ImportTokenKind
{
    /// <summary>An identifier, keyword or number.</summary>
    Word,
    /// <summary>One punctuation character.</summary>
    Punct,
    /// <summary>The content of a string literal, without its quotes.</summary>
    Text,
    /// <summary>The end of a logical line (Python only).</summary>
    Newline
}

/// <summary>One token and the 1-based line where it starts. <paramref name="Dynamic"/> is true for a string with interpolated or substituted parts.</summary>
internal readonly record struct ImportToken(ImportTokenKind Kind, string Text, int Line, bool Dynamic = false)
{
    public bool IsWord(string text) => Kind == ImportTokenKind.Word && string.Equals(Text, text, StringComparison.Ordinal);

    public bool IsPunct(char c) => Kind == ImportTokenKind.Punct && Text.Length == 1 && Text[0] == c;
}

/// <summary>
/// A small lexer for the languages <see cref="ImportExtractor"/> reads. It drops whitespace and comments, keeps string literals as
/// one token each (so text inside a string is never read as code) and counts lines on <c>\n</c> only, as git does. It never throws
/// and never reads past the end of its input; text it cannot follow (an unterminated string, a stray quote in JSX text) ends at the
/// end of the line.
/// </summary>
internal sealed class ImportScanner
{
    /// <summary>The most characters of one string literal that are kept.</summary>
    private const int MaxTextLength = 512;

    private static readonly HashSet<string> RegexKeywords = new(StringComparer.Ordinal)
    {
        "return", "typeof", "instanceof", "in", "of", "new", "delete", "void", "throw", "case", "do", "else", "yield", "await"
    };

    /// <summary>The deepest nesting of template literals and <c>${}</c> parts that is read; a deeper file throws, so the caller falls back to text matching instead of overflowing the stack.</summary>
    private const int MaxNesting = 64;

    private readonly string _s;
    private readonly bool _dollarInWords;
    private int _nesting;
    private readonly List<ImportToken> _tokens = [];
    private int _i;
    private int _line = 1;

    private ImportScanner(string text, bool dollarInWords)
    {
        _s = text;
        _dollarInWords = dollarInWords;
    }

    public static List<ImportToken> LexCSharp(string text)
    {
        var scanner = new ImportScanner(text, false);
        scanner.RunCSharp();
        return scanner._tokens;
    }

    public static List<ImportToken> LexScript(string text)
    {
        var scanner = new ImportScanner(text, true);
        scanner.RunScript();
        return scanner._tokens;
    }

    public static List<ImportToken> LexPython(string text)
    {
        var scanner = new ImportScanner(text, false);
        scanner.RunPython();
        return scanner._tokens;
    }

    public static List<ImportToken> LexJava(string text)
    {
        var scanner = new ImportScanner(text, true);
        scanner.RunJava();
        return scanner._tokens;
    }

    // ---- shared helpers ----

    private char Peek(int offset = 1) => _i + offset < _s.Length ? _s[_i + offset] : '\0';

    private bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c == '_' || (_dollarInWords && c == '$');

    private void Add(ImportTokenKind kind, string text, int line, bool interpolated = false) =>
        _tokens.Add(new ImportToken(kind, text, line, interpolated));

    private static void Append(StringBuilder sb, char c)
    {
        if (sb.Length < MaxTextLength)
            sb.Append(c);
    }

    private void SkipLineComment()
    {
        while (_i < _s.Length && _s[_i] != '\n')
            _i++;
    }

    private void SkipBlockComment()
    {
        _i += 2;
        while (_i < _s.Length)
        {
            if (_s[_i] == '*' && Peek() == '/')
            {
                _i += 2;
                return;
            }
            if (_s[_i] == '\n')
                _line++;
            _i++;
        }
    }

    private string ReadWord()
    {
        var start = _i;
        while (_i < _s.Length && IsWordPart(_s[_i]))
            _i++;
        return _s[start.._i];
    }

    /// <summary>Reads a string that ends at its closing quote or at the end of the line. <c>_i</c> is at the opening quote.</summary>
    private string ReadEscaped(char quote)
    {
        var sb = new StringBuilder();
        _i++;
        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (c == '\\')
            {
                if (Peek() == '\r' && Peek(2) == '\n')
                {
                    _line++;
                    _i += 3;
                    continue;
                }
                if (Peek() == '\n')
                    _line++;
                _i += 2;
                continue;
            }
            if (c == quote)
            {
                _i++;
                break;
            }
            if (c == '\n')
                break;
            Append(sb, c);
            _i++;
        }
        return sb.ToString();
    }

    /// <summary>Skips a character literal such as <c>'a'</c> or <c>'\''</c>. <c>_i</c> is at the opening quote.</summary>
    private void SkipCharLiteral()
    {
        _i++;
        while (_i < _s.Length && _s[_i] != '\n')
        {
            if (_s[_i] == '\\')
            {
                _i += 2;
                continue;
            }
            if (_s[_i] == '\'')
            {
                _i++;
                return;
            }
            _i++;
        }
    }

    private static bool IsWhitespace(char c) => char.IsWhiteSpace(c) || c == '﻿';

    // ---- C# ----

    private void RunCSharp()
    {
        var lineStart = true;
        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (c == '\n')
            {
                _line++;
                _i++;
                lineStart = true;
                continue;
            }
            if (IsWhitespace(c))
            {
                _i++;
                continue;
            }
            if (c == '/' && Peek() == '/')
            {
                SkipLineComment();
                continue;
            }
            if (c == '/' && Peek() == '*')
            {
                SkipBlockComment();
                continue;
            }
            if (c == '#' && lineStart)
            {
                // A preprocessor directive such as #region or #if: the rest of the line is not code.
                SkipLineComment();
                continue;
            }
            lineStart = false;
            if (TryReadCSharpString())
                continue;
            if (c == '\'')
            {
                SkipCharLiteral();
                continue;
            }
            if (c == '@' && IsWordPart(Peek()))
            {
                // A verbatim identifier such as @class.
                _i++;
                var identifierLine = _line;
                Add(ImportTokenKind.Word, ReadWord(), identifierLine);
                continue;
            }
            if (IsWordPart(c))
            {
                var wordLine = _line;
                Add(ImportTokenKind.Word, ReadWord(), wordLine);
                continue;
            }
            Add(ImportTokenKind.Punct, c.ToString(), _line);
            _i++;
        }
    }

    /// <summary>Reads a regular, verbatim, interpolated or raw string literal at <c>_i</c>. Returns false when none starts there.</summary>
    private bool TryReadCSharpString()
    {
        var quoteAt = _i;
        var dollars = 0;
        var verbatim = false;
        while (quoteAt < _s.Length && quoteAt - _i < 8 && (_s[quoteAt] == '$' || _s[quoteAt] == '@'))
        {
            if (_s[quoteAt] == '$')
                dollars++;
            else
                verbatim = true;
            quoteAt++;
        }
        if (quoteAt >= _s.Length || _s[quoteAt] != '"')
            return false;

        var startLine = _line;
        var quotes = 0;
        while (quoteAt + quotes < _s.Length && _s[quoteAt + quotes] == '"')
            quotes++;

        if (quotes >= 3 && !verbatim)
        {
            // A raw string literal ends at a run of at least as many quotes as it started with.
            var contentStart = quoteAt + quotes;
            var k = contentStart;
            var end = _s.Length;
            var next = _s.Length;
            while (k < _s.Length)
            {
                if (_s[k] == '"')
                {
                    var run = 0;
                    while (k + run < _s.Length && _s[k + run] == '"')
                        run++;
                    if (run >= quotes)
                    {
                        end = k;
                        next = k + run;
                        break;
                    }
                    k += run;
                    continue;
                }
                k++;
            }
            var content = _s[contentStart..end];
            foreach (var ch in content)
            {
                if (ch == '\n')
                    _line++;
            }
            _i = next;
            Add(ImportTokenKind.Text, content.Length > MaxTextLength ? content[..MaxTextLength] : content, startLine, dollars > 0 && content.Contains('{'));
            return true;
        }

        if (quotes == 2 && !verbatim)
        {
            // An empty string.
            _i = quoteAt + 2;
            Add(ImportTokenKind.Text, "", startLine);
            return true;
        }

        _i = quoteAt + 1;
        var sb = new StringBuilder();
        var interpolated = false;
        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (verbatim)
            {
                if (c == '"')
                {
                    if (Peek() == '"')
                    {
                        Append(sb, '"');
                        _i += 2;
                        continue;
                    }
                    _i++;
                    break;
                }
            }
            else
            {
                if (c == '\\')
                {
                    if (Peek() == '\n')
                        _line++;
                    _i += 2;
                    continue;
                }
                if (c == '"')
                {
                    _i++;
                    break;
                }
                if (c == '\n')
                    break;
            }
            if (dollars > 0 && c == '{')
            {
                if (Peek() == '{')
                {
                    Append(sb, '{');
                    _i += 2;
                    continue;
                }
                interpolated = true;
                _i++;
                SkipCSharpHole();
                continue;
            }
            if (dollars > 0 && c == '}' && Peek() == '}')
            {
                Append(sb, '}');
                _i += 2;
                continue;
            }
            if (c == '\n')
                _line++;
            Append(sb, c);
            _i++;
        }
        Add(ImportTokenKind.Text, sb.ToString(), startLine, interpolated);
        return true;
    }

    /// <summary>Skips the expression of an interpolation hole. <c>_i</c> is just after the opening brace.</summary>
    private void SkipCSharpHole()
    {
        var depth = 1;
        while (_i < _s.Length && depth > 0)
        {
            var c = _s[_i];
            if (c == '{')
            {
                depth++;
                _i++;
            }
            else if (c == '}')
            {
                depth--;
                _i++;
            }
            else if (c == '"')
            {
                SkipNestedCSharpString();
            }
            else if (c == '\'')
            {
                SkipCharLiteral();
            }
            else
            {
                if (c == '\n')
                    _line++;
                _i++;
            }
        }
    }

    /// <summary>Skips a string literal inside an interpolation hole. <c>_i</c> is at the opening quote.</summary>
    private void SkipNestedCSharpString()
    {
        var verbatim = _i > 0 && _s[_i - 1] == '@';
        _i++;
        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (verbatim)
            {
                if (c == '"')
                {
                    if (Peek() == '"')
                    {
                        _i += 2;
                        continue;
                    }
                    _i++;
                    return;
                }
                if (c == '\n')
                    _line++;
                _i++;
                continue;
            }
            if (c == '\\')
            {
                _i += 2;
                continue;
            }
            if (c == '"')
            {
                _i++;
                return;
            }
            if (c == '\n')
                return;
            _i++;
        }
    }

    // ---- TypeScript and JavaScript ----

    private void RunScript()
    {
        if (_s.StartsWith("#!", StringComparison.Ordinal))
            SkipLineComment();
        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (c == '\n')
            {
                _line++;
                _i++;
                continue;
            }
            if (IsWhitespace(c))
            {
                _i++;
                continue;
            }
            if (c == '/' && Peek() == '/')
            {
                SkipLineComment();
                continue;
            }
            if (c == '/' && Peek() == '*')
            {
                SkipBlockComment();
                continue;
            }
            if (c == '\'' || c == '"')
            {
                var stringLine = _line;
                Add(ImportTokenKind.Text, ReadEscaped(c), stringLine);
                continue;
            }
            if (c == '`')
            {
                var templateLine = _line;
                var template = ReadTemplate(out var substituted);
                Add(ImportTokenKind.Text, template, templateLine, substituted);
                continue;
            }
            if (c == '/' && RegexAllowed() && TrySkipRegex())
                continue;
            if (IsWordPart(c))
            {
                var wordLine = _line;
                Add(ImportTokenKind.Word, ReadWord(), wordLine);
                continue;
            }
            Add(ImportTokenKind.Punct, c.ToString(), _line);
            _i++;
        }
    }

    /// <summary>Reads a template literal. <c>_i</c> is at the opening backtick. <paramref name="substituted"/> is true when it has a <c>${}</c> part.</summary>
    private string ReadTemplate(out bool substituted)
    {
        substituted = false;
        if (++_nesting > MaxNesting)
            throw new InvalidOperationException("Template literals are nested too deeply.");
        var sb = new StringBuilder();
        var closed = false;
        _i++;
        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (c == '\\')
            {
                if (Peek() == '\n')
                    _line++;
                _i += 2;
                continue;
            }
            if (c == '`')
            {
                _i++;
                closed = true;
                break;
            }
            if (c == '$' && Peek() == '{')
            {
                substituted = true;
                _i += 2;
                SkipScriptHole();
                continue;
            }
            if (c == '\n')
                _line++;
            Append(sb, c);
            _i++;
        }
        // A template that never closes means the lexer has lost track of the code (for example a slash read as a division that was a regular expression), so nothing after it can be trusted.
        if (!closed)
            throw new InvalidOperationException("A template literal is not closed.");
        _nesting--;
        return sb.ToString();
    }

    /// <summary>Skips the expression of a <c>${}</c> part. <c>_i</c> is just after the opening brace.</summary>
    private void SkipScriptHole()
    {
        if (++_nesting > MaxNesting)
            throw new InvalidOperationException("Template literals are nested too deeply.");
        var depth = 1;
        while (_i < _s.Length && depth > 0)
        {
            var c = _s[_i];
            if (c == '{')
            {
                depth++;
                _i++;
            }
            else if (c == '}')
            {
                depth--;
                _i++;
            }
            else if (c == '\'' || c == '"')
            {
                ReadEscaped(c);
            }
            else if (c == '`')
            {
                ReadTemplate(out _);
            }
            else if (c == '/' && Peek() == '/')
            {
                SkipLineComment();
            }
            else if (c == '/' && Peek() == '*')
            {
                SkipBlockComment();
            }
            else
            {
                if (c == '\n')
                    _line++;
                _i++;
            }
        }
        if (depth > 0)
            throw new InvalidOperationException("A template substitution is not closed.");
        _nesting--;
    }

    /// <summary>True when a slash at this point starts a regular expression literal rather than a division.</summary>
    private bool RegexAllowed()
    {
        if (_tokens.Count == 0)
            return true;
        var previous = _tokens[_tokens.Count - 1];
        return previous.Kind switch
        {
            ImportTokenKind.Punct => previous.Text is not (")" or "]" or "}"),
            ImportTokenKind.Word => RegexKeywords.Contains(previous.Text),
            _ => false
        };
    }

    /// <summary>Skips a regular expression literal that starts at <c>_i</c> and ends on the same line. Returns false when none does.</summary>
    private bool TrySkipRegex()
    {
        var j = _i + 1;
        var inClass = false;
        while (j < _s.Length)
        {
            var c = _s[j];
            if (c == '\n')
                return false;
            if (c == '\\')
            {
                if (j + 1 < _s.Length && _s[j + 1] == '\n')
                    return false;
                j += 2;
                continue;
            }
            if (c == '[')
                inClass = true;
            else if (c == ']')
                inClass = false;
            else if (c == '/' && !inClass)
            {
                _i = j + 1;
                Add(ImportTokenKind.Word, "<regex>", _line);
                return true;
            }
            j++;
        }
        return false;
    }

    // ---- Python ----

    private void RunPython()
    {
        var depth = 0;
        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (c == '\n')
            {
                if (depth == 0 && _tokens.Count > 0 && _tokens[_tokens.Count - 1].Kind != ImportTokenKind.Newline)
                    Add(ImportTokenKind.Newline, "\n", _line);
                _line++;
                _i++;
                continue;
            }
            if (c == '\\' && Peek() == '\n')
            {
                // A backslash at the end of a line continues the logical line.
                _line++;
                _i += 2;
                continue;
            }
            if (c == '\\' && Peek() == '\r' && Peek(2) == '\n')
            {
                _line++;
                _i += 3;
                continue;
            }
            if (IsWhitespace(c))
            {
                _i++;
                continue;
            }
            if (c == '#')
            {
                SkipLineComment();
                continue;
            }
            if (c == '\'' || c == '"')
            {
                ReadPythonString();
                continue;
            }
            if (IsWordPart(c))
            {
                var wordLine = _line;
                var word = ReadWord();
                if (_i < _s.Length && (_s[_i] == '\'' || _s[_i] == '"') && IsPythonStringPrefix(word))
                {
                    ReadPythonString();
                    continue;
                }
                Add(ImportTokenKind.Word, word, wordLine);
                continue;
            }
            if (c == '(' || c == '[' || c == '{')
                depth++;
            else if ((c == ')' || c == ']' || c == '}') && depth > 0)
                depth--;
            Add(ImportTokenKind.Punct, c.ToString(), _line);
            _i++;
        }
    }

    private static bool IsPythonStringPrefix(string word)
    {
        if (word.Length is 0 or > 2)
            return false;
        foreach (var c in word)
        {
            if ("rRbBuUfF".IndexOf(c) < 0)
                return false;
        }
        return true;
    }

    /// <summary>Reads a single-quoted, double-quoted or triple-quoted string. <c>_i</c> is at the opening quote.</summary>
    private void ReadPythonString()
    {
        var startLine = _line;
        var quote = _s[_i];
        var triple = _i + 2 < _s.Length && _s[_i + 1] == quote && _s[_i + 2] == quote;
        var sb = new StringBuilder();
        if (triple)
        {
            _i += 3;
            while (_i < _s.Length)
            {
                var c = _s[_i];
                if (c == '\\')
                {
                    if (Peek() == '\n')
                        _line++;
                    _i += 2;
                    continue;
                }
                if (c == quote && Peek() == quote && Peek(2) == quote)
                {
                    _i += 3;
                    break;
                }
                if (c == '\n')
                    _line++;
                Append(sb, c);
                _i++;
            }
        }
        else
        {
            sb.Append(ReadEscaped(quote));
        }
        Add(ImportTokenKind.Text, sb.ToString(), startLine);
    }

    // ---- Java ----

    private void RunJava()
    {
        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (c == '\n')
            {
                _line++;
                _i++;
                continue;
            }
            if (IsWhitespace(c))
            {
                _i++;
                continue;
            }
            if (c == '/' && Peek() == '/')
            {
                SkipLineComment();
                continue;
            }
            if (c == '/' && Peek() == '*')
            {
                SkipBlockComment();
                continue;
            }
            if (c == '"')
            {
                ReadJavaString();
                continue;
            }
            if (c == '\'')
            {
                SkipCharLiteral();
                continue;
            }
            if (IsWordPart(c))
            {
                var wordLine = _line;
                Add(ImportTokenKind.Word, ReadWord(), wordLine);
                continue;
            }
            Add(ImportTokenKind.Punct, c.ToString(), _line);
            _i++;
        }
    }

    /// <summary>Reads a string or a text block. <c>_i</c> is at the opening quote.</summary>
    private void ReadJavaString()
    {
        var startLine = _line;
        if (Peek() == '"' && Peek(2) == '"')
        {
            var sb = new StringBuilder();
            _i += 3;
            while (_i < _s.Length)
            {
                var c = _s[_i];
                if (c == '\\')
                {
                    if (Peek() == '\n')
                        _line++;
                    _i += 2;
                    continue;
                }
                if (c == '"' && Peek() == '"' && Peek(2) == '"')
                {
                    _i += 3;
                    break;
                }
                if (c == '\n')
                    _line++;
                Append(sb, c);
                _i++;
            }
            Add(ImportTokenKind.Text, sb.ToString(), startLine);
            return;
        }
        Add(ImportTokenKind.Text, ReadEscaped('"'), startLine);
    }
}
